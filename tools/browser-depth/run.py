from pathlib import Path
import hashlib,json,sys,subprocess
sys.path.insert(0,'tools/e2d')
from run_experiment import load_matched_encoder,run_e2d_variant,FrozenTextEncoder,obj,read,variant_specs
d=Path('results/browser-depth-v1/run01')
base=Path('results/e2d/run01')
depth=Path('planning/phase4/browser-depth-v1')
def sha(f):return hashlib.sha256(Path(f).read_bytes()).hexdigest()
def save(f,x):(d/f).write_text(json.dumps(x,indent=2,allow_nan=False))
def lines(f,rows):f.write_bytes(''.join(json.dumps(r,allow_nan=False)+'\n' for r in rows).encode())
def check(files):
 for f,h in files.items():assert sha(f)==h,f
m={}
for f in [base/'manifest.json',Path('results/e2c/manifest.json'),Path('results/e1/lock.json')]:
 x=obj(f);check(x);print(f,len(x),flush=True);m.update(x)
for f in ['score.py','blind.jsonl']:
 assert sha(depth/f)==obj(depth/'manifest.json')['files'][f]
graph=Path('.tools/e2-checkpoints/C42-int8.onnx')
assert sha(graph)==obj(Path('results/e2c/C42-export.json'))['artifacts']['int8']['sha256']
for f in [graph,Path('.tools/models/model_quint8_avx2.onnx'),Path('.tools/models/tokenizer.json'),Path(__file__),depth/'manifest.json',depth/'score.py',depth/'blind.jsonl',Path('tools/phase4d/config.json'),*Path('tools/phase4d/core').glob('*.py'),Path('tools/e1/head.py'),Path('tools/e1_hybrid/run_e1_hybrid.py')]:
 m[str(f)]=sha(f)
config=obj(Path('tools/phase4d/config.json'))
rec=int(obj(base/'d2_fit_summary.json')['chosen_recovery_hold_limit_steps'])
diag=obj(Path('results/e2c/diagnostics.json'))
variants=[(tag,s) for tag in ('E1','C42') for s in variant_specs() if s[0] in ('CRT','Full')]
assert len(variants)==4
d.mkdir(parents=True,exist_ok=True)
assert not (d/'lock.json').exists()
save('freeze.json',dict(files=m,variants=variants,recovery=rec,bootstrap='10k paired family draws by slice, seed 20261229'))
bh=read(Path('planning/phase4/browser-hard-v1/blind.jsonl'))
def strip(x):return {k:v for k,v in x.items() if k!='latency_ms'}
def run(tag,s,sessions):
 name,one,two,three,always=s
 return run_e2d_variant(tag+'-'+name,sessions,config,diag[tag]['cal'],FrozenTextEncoder('lr'),load_matched_encoder(tag),one,two,three,obj(base/('d2_'+tag+'.json')),always,d1_recovery_steps=rec)
for tag,s in variants:
 f=base/'predictions'/(tag+'-'+s[0]+'-browser_hard.jsonl')
 assert sha(f)==obj(base/'prediction_hashes.json')[f.name]
 rows,_=run(tag,s,bh)
 ref=read(f)
 assert len(rows)==len(ref)==493
 for a,b in zip(rows,ref):assert strip(a)==strip(b),(a,b)
 print(tag,s[0],'control 493/493',flush=True)
blind=read(depth/'blind.jsonl')
allowed=set('MinuteOffset App Topic IsPassiveMedia IsInPlannedBreak IsPaused MediaJustEnded SwitchedToBuilding ContinuousWorkMinutes PrivateWindow MissingContext AtCheckIn UserInput MinutesSinceReminder'.split())
assert set().union(*(v.keys() for x in blind for v in x['Steps']))==allowed
def stream():
 for i,x in enumerate(blind):
  yield dict(Id=i,Goal=x['Goal'],Steps=(dict(v) for v in x['Steps']))
files=[];stats={}
for tag,s in variants:
 name=tag+'-'+s[0]
 rows,st=run(tag,s,stream())
 assert len(rows)==899
 for r in rows:r['id']=blind[r['id']]['Id']
 lines(d/(name+'.trace.jsonl'),rows)
 f=d/(name+'.jsonl');files.append(f)
 lines(f,({k:r[k] for k in ('id','minute','event')} for r in rows))
 stats[name]=st
 print(name,len(rows),st['wall_s'],flush=True)
check(m)
save('costs.json',stats)
subprocess.run([sys.executable,depth/'score.py','lock',d/'lock.json',*files],check=True)
print('All predictions locked',flush=True)
