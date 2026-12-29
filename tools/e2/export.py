"""Replace exactly the final block inside the original FP32 and dynamic UINT8 graphs."""
import sys,os
from pathlib import Path
os.environ.update(OMP_NUM_THREADS='2',OPENBLAS_NUM_THREADS='1')
import numpy as np,onnx,onnxruntime as ort,hashlib,json
from safetensors.numpy import load_file
from onnx.numpy_helper import to_array,from_array
from tokenizers import Tokenizer
P=Path('results/e2/pilot')
W=Path('.tools/e2-checkpoints')
M=Path('.tools/models')
def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def quant(x):
    scale=np.abs(x).max(axis=0)/np.float32(127.5)
    assert (scale>0).all()
    return dict(_scale=scale,_zero_point=np.full(scale.shape,128,dtype=np.uint8),
        _quantized=np.clip(np.round(x/scale)+128,0,255).astype(np.uint8))
def update(tag):
    current=W/(tag+'-270.safetensors')
    stats=json.loads((P/(tag+'.json')).read_text())['270']
    assert sha(current)==stats['sha256']
    v=load_file(str(current))
    source=load_file('.tools/e2-source/model.safetensors')
    fg,qg=[onnx.load(M/file) for file in ('model.onnx','model_quint8_avx2.onnx')]
    fp,qp=[{x.name:x for x in graph.graph.initializer} for graph in (fg,qg)]
    def put(store,k,x):
        assert x.shape==to_array(store[k]).shape and np.isfinite(x).all()
        if np.array_equal(x,to_array(store[k])):return
        assert to_array(store[k]).dtype==x.dtype
        if store[k].raw_data:store[k].raw_data=np.ascontiguousarray(x).tobytes()
        else:
            assert store[k].float_data
            store[k].float_data[:]=x.reshape(-1).tolist()
    changes={}
    for k,x in v.items():
        key='encoder.layer.5.'+k
        before=source[key]
        if x.ndim==1:
            assert np.array_equal(before,to_array(fp[key])) and np.array_equal(before,to_array(qp[key]))
            put(fp,key,x);put(qp,key,x)
            changes[k]=key
        else:
            candidates=[name for name,t in fp.items() if name.startswith('onnx::MatMul') and np.array_equal(to_array(t),before.T)]
            assert len(candidates)==1,key
            name=candidates[0]
            for suffix,z in quant(before.T).items():assert np.array_equal(z,to_array(qp[name+suffix])),name
            put(fp,name,x.T)
            for suffix,z in quant(x.T).items():put(qp,name+suffix,z)
            changes[k]=name
    assert len(changes)==len(set(changes.values()))==16
    files={}
    for graph,prec,origin in [(fg,'fp32','model.onnx'),(qg,'int8','model_quint8_avx2.onnx')]:
        path=W/(tag+'-'+prec+'.onnx')
        onnx.checker.check_model(graph)
        onnx.save(graph,path)
        assert path.stat().st_size==(M/origin).stat().st_size
        files[prec]=dict(sha256=sha(path),bytes=path.stat().st_size)
    return dict(verified_changes=changes,artifacts=files)
if __name__=='__main__':
    for tag in sys.argv[1:]:
        res=update(tag)
        (P/(tag+'-export.json')).write_text(json.dumps(res,indent=2))
        print(tag,res['artifacts'])
