"""Frozen Phase 4D feature path. No training dependency in the inference code."""
from pathlib import Path
import hashlib, json, os, sys, math
for v in ('OPENBLAS_NUM_THREADS','OMP_NUM_THREADS','MKL_NUM_THREADS','RAYON_NUM_THREADS'):os.environ[v]='1'
sys.path.insert(0,str(Path('tools/phase4d').resolve()))
from core.encoder import FrozenTextEncoder,score_head,topic_tokens
OUT=Path('results/e1')
BASE=Path('planning/phase4')
DATA=BASE/'minilm-en-v4'
DEV=BASE/'minilm-en-v1'
def read(p):return [json.loads(x) for x in p.read_text(encoding='utf8').splitlines()]
def obj(p):return json.loads(p.read_text(encoding='utf8'))
def dump(name,x): (OUT/name).write_text(json.dumps(x,indent=2)+'\n',encoding='utf8')
def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()
def verify():
    for f,h in obj(Path('results/browser-hard-v1/frozen.json')).items():assert sha(Path(f))==h,f
    for f,h in obj(DATA/'manifest.json')['files'].items():assert sha(DATA/f)==h,f
def features(x,f,kind):
    sim=f['similarity']/3
    z=[sim]
    if kind=='cos':return z
    a,b=map(topic_tokens,(x['goal'],x['topic']))
    same=len(a&b)
    z.extend([same/max(1,len(a)),same/max(1,len(b)),float(same>0),len(a),len(b)])
    if kind=='compact':return z
    u=[f['g'+str(i)] for i in range(384)]
    v=[f['t'+str(i)] for i in range(384)]
    z.extend([sum(abs(l-r) for l,r in zip(u,v)),max(abs(l-r) for l,r in zip(u,v)),sum(abs(l*r) for l,r in zip(u,v))])
    if kind=='interaction':z.extend(l*r for l,r in zip(u,v))
    return z
def logit(model,x,f):
    return model['bias']+sum(a*b for a,b in zip(features(x,f,model['features']),model['weights'],strict=True))
def baseline(encoder,f):
    return -score_head(encoder.semantic_head,f)['unrelated']
class Candidate(FrozenTextEncoder):
    def __init__(self,**kwargs):
        super().__init__('int8',**kwargs)
        self.head=obj(OUT/'e1.json')
        self.semantic_head=self.params['semantic']={}
    def predict_heads(self,x,f):
        action,logits,_,_=super().predict_heads(x,f)
        y=logit(self.head,x,f)
        return action,logits,'aligned' if y>=0 else 'unrelated',-y
