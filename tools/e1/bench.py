from head import *
import statistics as st,time,subprocess
from core.runner import run_variant
def worker(name):
    import psutil
    p=psutil.Process()
    config=obj(Path('tools/phase4d/config.json'))
    sessions=read(BASE/'browser-hard-v1/blind.jsonl')
    rows=read(DEV/'development.jsonl')
    t=time.perf_counter()
    lr=FrozenTextEncoder('lr')
    enc=FrozenTextEncoder('int8',enable_cache=True) if name=='E0' else Candidate(enable_cache=True)
    assert enc.session
    init=(time.perf_counter()-t)*1000
    preds,stats=run_variant('H4',sessions,config,lr,enc)
    mem=p.memory_info()
    for r in preds:r.pop('latency_ms',None)
    fp=OUT/(name+'-H4.jsonl')
    if fp.exists():assert read(fp)==preds
    else:fp.write_text(''.join(json.dumps(r)+'\n' for r in preds))
    i=stats['int8_stats']
    dur=[];hd=[]
    cpu=time.process_time()
    for x in rows:
        enc.clear_cache()
        t=time.perf_counter()
        f,_=enc.encode_pair_uncached_exact(x['goal'],x['topic'])
        th=time.perf_counter()
        if name=='E0': baseline(enc,f)
        else: logit(enc.head,x,f)
        end=time.perf_counter()
        dur.append((end-t)*1e3)
        hd.append((end-th)*1e6)
    return dict(name=name,init_ms=init,h4_cpu_s=stats['cpu_seconds'],h4_wall_s=stats['wall_seconds'],h4_p95_ms=stats['latency_p95_ms'],private_mib=mem.private/2**20,peak_mib=mem.peak_wset/2**20,forwards=i['forward_calls'],routed=i['int8_routed_steps'],pair_p50_ms=st.median(dur),pair_p95_ms=sorted(dur)[142],head_p50_us=st.median(hd),pair_cpu_s=time.process_time()-cpu)
if len(sys.argv)>1:print(json.dumps(worker(sys.argv[1])))
else:
    runs=[]
    for name in ['E0','E1','E1','E0']*2:
        runs.append(json.loads(subprocess.check_output([sys.executable,__file__,name],text=True)))
        dump('cost-runs.json',runs)
    med={name:{k:st.median(r[k] for r in runs if r['name']==name) for k in runs[0] if k!='name'} for name in ['E0','E1']}
    dump('cost.json',med)
    print(med)
