"""Controlled last-block fine tuning. Run in the isolated e2-env from the repo root."""
import os,sys,hashlib,json,time,random,math
from pathlib import Path
os.environ.update(HF_HUB_OFFLINE='1',TOKENIZERS_PARALLELISM='false',CUBLAS_WORKSPACE_CONFIG=':4096:8',OPENBLAS_NUM_THREADS='1',OMP_NUM_THREADS='4')
sys.path.insert(0,'planning/e2')
from schedule import schedule,load
from collections import defaultdict
import numpy as np,torch,onnxruntime as ort
from torch.nn import functional as F
from transformers import BertModel
from tokenizers import Tokenizer
from safetensors.torch import save_file,load_file

src=Path('.tools/e2-source')
models=Path('.tools/models')
dev=Path('planning/phase4/minilm-en-v1')
out=Path('results/e2/pilot')
weights=Path('.tools/e2-checkpoints')
def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def dump(name,x):
    (out/name).write_text(json.dumps(x,indent=2,allow_nan=False)+'\n')
def fixture(f):
    path=dev/f
    assert sha(path)==json.loads((dev/'manifest.json').read_text())['sha256'][f]
    return list(map(json.loads,path.read_text(encoding='utf8').splitlines()))
def new_model():
    return BertModel.from_pretrained(str(src),local_files_only=True,use_safetensors=True,attn_implementation='eager').eval()
def unit(x,m):return F.normalize((x.float()*m[:,:,None]).sum(1)/m.sum(1,keepdim=True),dim=-1)
def metrics(vec,rows,cc):
    def sim(a,b):return float(np.dot(vec[a],vec[b]))
    def gap(r):return sim(r['anchor'],r['positive'])-sim(r['anchor'],r['negative'])
    scores=[gap(r) for r in rows]
    grouped=defaultdict(list)
    for r,s in zip(rows,scores):grouped[r['anchor']].append(s)
    return dict(wins=sum(s>0 for s in scores),ties=sum(s==0 for s in scores),full_goals=sum(min(g)>0 for g in grouped.values()),mean_gap=float(np.mean(scores)),
        continuity=sum(sim(p,a)>sim(p,b) for p,a,b in cc),gaps=scores)
def devset():
    rows=fixture('development-triplets.jsonl')
    c=defaultdict(dict)
    key={x['id']:x for x in fixture('continuity-key.jsonl')}
    for x in fixture('continuity-inputs.jsonl'):
        k=key[x['id']]
        c[k['group']][k['expected']]=x['next']
        c[k['group']]['prior']=x['prior']
    cc=[(g['prior'],g['continue'],next(v for k,v in g.items() if k not in ('prior','continue'))) for g in c.values()]
    assert len(cc)==32 and len(rows)==120
    return rows,cc
def main():
    out.mkdir(exist_ok=True,parents=True);weights.mkdir(exist_ok=True,parents=True)
    assert not (out/'complete.json').exists()
    hashes={s['rfilename']:s['lfs']['sha256'] for s in json.loads((src/'revision.json').read_text())['siblings'] if 'lfs' in s}
    assert sha(src/'model.safetensors')==hashes['model.safetensors']
    assert sha(models/'model.onnx')==hashes['onnx/model.onnx']
    assert sha(models/'tokenizer.json')==json.loads(Path('planning/e2/audit.json').read_text())['tokenizer']
    device='cuda' if torch.cuda.is_available() else 'cpu'
    print(torch.__version__,device,flush=True)
    torch.set_num_threads(4)
    torch.use_deterministic_algorithms(True)
    torch.backends.cuda.matmul.allow_tf32=False
    triples=load('train-triplets.jsonl')
    rows,cc=devset()
    traintexts=sorted({s for r in triples for s in r.values()})
    valtexts=sorted({r[k] for r in rows for k in ('anchor','positive','negative')}|{x for t in cc for x in t})
    text=traintexts+valtexts
    pos={t:i for i,t in enumerate(traintexts)}
    tok=Tokenizer.from_file(str(models/'tokenizer.json'))
    tok.no_padding();tok.enable_truncation(max_length=128)
    def tokens(ss):
        ids=[z.ids for z in tok.encode_batch(ss)]
        size=max(map(len,ids))
        return torch.tensor([r+[0]*(size-len(r)) for r in ids],device=device)
    model=new_model().to(device)
    model.requires_grad_(False)
    block=model.encoder.layer[-1]
    block.requires_grad_(True)
    start={k:v.detach().clone() for k,v in block.state_dict().items()}
    def prefix(ids):
        m=ids.ne(0).long()
        att=(1.-m[:,None,None,:].float())*torch.finfo(torch.float32).min
        with torch.no_grad():
            x=model.embeddings(input_ids=ids)
            for layer in model.encoder.layer[:-1]:x=layer(x,attention_mask=att)[0]
        return x,m,att
    def last(x,m,att):return unit(block(x,attention_mask=att)[0],m)
    cfg=ort.SessionOptions();cfg.intra_op_num_threads=2;cfg.inter_op_num_threads=1
    sess=ort.InferenceSession(str(models/'model.onnx'),cfg,providers=['CPUExecutionProvider'])
    sample=traintexts[::41]+['', '!?', 'MiXeD café / video #3']+['yes '*k for k in [1,16,125,126,157]]
    worst=0.
    with torch.no_grad():
        for s in sample:
            ids=tokens([s]);m=ids.ne(0).long()
            a=unit(model(ids,attention_mask=m).last_hidden_state,m)
            b=last(*prefix(ids))
            a1=ids.cpu().numpy()
            ref=sess.run(None,dict(input_ids=a1,attention_mask=m.cpu().numpy(),token_type_ids=np.zeros_like(a1)))[0].mean(1)[0]
            worst=max(worst,float(np.max(abs(ref/np.linalg.norm(ref)-a.cpu().numpy()[0]))),float((a-b).abs().max()))
    assert worst<1e-4,worst
    ids=tokens(text)
    cache=tuple(torch.cat(col) for col in zip(*(prefix(chunk) for chunk in ids.split(64))))
    lengths=cache[1].sum(1).tolist()
    def lookup(ix):
        end=max(lengths[j] for j in ix)
        order=torch.tensor(ix,device=device)
        return last(cache[0].index_select(0,order)[:,:end],cache[1].index_select(0,order)[:,:end],cache[2].index_select(0,order)[:,:,:,:end])
    def checkgrad(x):
        block.zero_grad(set_to_none=True)
        x[:,::7].sum().backward()
        assert all(p.grad is None for p in model.parameters() if not p.requires_grad)
        return torch.cat([p.grad.flatten() for p in block.parameters()])
    raw=tokens(traintexts[:12])
    grad=checkgrad(last(*prefix(raw)))
    grad2=checkgrad(lookup(list(range(12))))
    error=float(torch.linalg.vector_norm(grad-grad2)/torch.linalg.vector_norm(grad))
    assert error<1e-4,error
    del grad,grad2
    def evaluate():
        block.eval()
        with torch.no_grad():
            vv=torch.cat([last(*part) for part in zip(*(a[len(traintexts):].split(64) for a in cache))]).cpu().numpy()
            res=metrics(dict(zip(valtexts,vv)),rows,cc)
        block.train()
        return res
    baseline=evaluate()
    meta=dict(device=device,torch=str(torch.__version__),gpu=torch.cuda.get_device_name() if device=='cuda' else None,
        parameters=sum(p.numel() for p in model.parameters()),trainable=sum(p.numel() for p in block.parameters()),
        max_abs_error=worst,parity_texts=len(sample),relative_grad_error=error,baseline=baseline,source=hashes['model.safetensors'],fit_sha=sha(Path(__file__)))
    dump('parity.json',meta)
    print('Parity',worst,error,'base',baseline['wins'],baseline['continuity'],flush=True)
    results={}
    for seed in (42,17,73):
        for arm in ('A','B'):
            tag=arm+str(seed)
            random.seed(seed);torch.manual_seed(seed)
            block.load_state_dict(start);block.train()
            if device=='cuda':torch.cuda.reset_peak_memory_stats()
            params=list(block.named_parameters())
            optimizer=torch.optim.AdamW([dict(params=[p for k,p in params if p.ndim==2],weight_decay=.01),
                dict(params=[p for k,p in params if p.ndim!=2],weight_decay=0.)],lr=1e-5,foreach=True)
            log=[];run={};then=time.perf_counter()
            for epoch in (1,2):
                for step,batch in enumerate(schedule(seed,epoch),1):
                    lr=1e-5*min(1.,step/27) if epoch==1 else 5e-6
                    for g in optimizer.param_groups:g['lr']=lr
                    optimizer.zero_grad(set_to_none=True)
                    total=sum(w for i,w in batch)
                    cumulative=torch.zeros((),device=device)
                    for off in range(0,len(batch),4):
                        micro=batch[off:off+4]
                        ix=[pos[triples[i-1][k]] for i,w in micro for k in ('anchor','positive','negative')]
                        v=lookup(ix).view(-1,3,384)
                        gap=(v[:,0]*(v[:,1]-v[:,2])).sum(-1)
                        err=.1-gap
                        loss=F.relu(err) if arm=='A' else .05*F.softplus(err/.05)
                        loss=(loss*torch.tensor([w for i,w in micro],device=device)).sum()/total
                        cumulative+=loss.detach()
                        loss.backward()
                    norm=torch.nn.utils.clip_grad_norm_(block.parameters(),1.,error_if_nonfinite=True)
                    optimizer.step()
                    log.append([lr,cumulative.item(),norm.item()])
                    if step==1 and epoch==1:
                        assert all(torch.isfinite(p).all() for p in block.parameters())
                        print(tag,'first step OK',flush=True)
                    if step in (135,270):
                        marker=str((epoch-1)*270+step)
                        res=evaluate()
                        path=weights/(tag+'-'+marker+'.safetensors')
                        save_file({k:v.detach().cpu().contiguous() for k,v in block.state_dict().items()},str(path))
                        run[marker]=dict(**res,seconds=time.perf_counter()-then,sha256=sha(path),
                            peak_mib=torch.cuda.max_memory_allocated()/2**20 if device=='cuda' else None,
                            reserved_mib=torch.cuda.max_memory_reserved()/2**20 if device=='cuda' else None)
                        print(tag,marker,res['wins'],res['full_goals'],res['continuity'],round(run[marker]['seconds'],2),flush=True)
                        dump(tag+'.json',run)
                if epoch==1 and not (run['270']['wins']>max(baseline['wins'],run['135']['wins']) and run['270']['full_goals']>=baseline['full_goals'] and run['270']['continuity']>=baseline['continuity']):break
            dump(tag+'-steps.json',log)
            results[tag]=run
    dump('complete.json',results)
if __name__=='__main__':main()
