"""Compare paired family outcomes without treating multiple seeds as more examples."""
from pathlib import Path
import json,hashlib,random,statistics as st
from collections import defaultdict
p=Path('results/e2/pilot')
def read(name):return json.loads((p/name).read_text())
def raw(name):return [json.loads(x) for x in Path('planning/phase4/minilm-en-v1',name).read_text(encoding='utf8').splitlines()]
def sha(file):return hashlib.sha256(file.read_bytes()).hexdigest()
def write(name,result):(p/name).write_text(json.dumps(result,indent=2)+'\n')
tr=raw('development-triplets.jsonl')
dev=[x for x in raw('development.jsonl') if x['relation']!='uncertain']
par=read('parity.json')
allruns=read('complete.json')
secondary=read('comparison.json')|read('extra.json')
assert len(secondary)==7
metrics={}
cases={}
for tag,r in secondary.items():
    a=par['baseline'] if tag=='E1' else allruns[tag]['270']
    if tag!='E1':
        assert len(read(tag+'-steps.json'))==270
        assert sha(Path('.tools/e2-checkpoints')/(tag+'-270.safetensors'))==a['sha256']
    preds={x['id']:x['logit']>=0 for x in read(tag+'-dev.json')}
    cases[tag]=dict(ranking=[int(x>0) for x in a['gaps']],binary=[int(preds[x['id']]==(x['relation']=='relevant')) for x in dev])
    metrics[tag]=dict(rank=a['wins'],full=a['full_goals'],gap=a['mean_gap'],continuity=a['continuity'],seconds=a.get('seconds'),
                      int8_rank=r['int8']['rank'],int8_errors_train=r['train_wrong'],**r['refit'],session=r['H4_legacy_action_diagnostic'])
    assert sum(cases[tag]['binary'])==r['refit']['correct']
def vector(k,m):
    if k=='E1':return cases[k][m]
    return list(map(st.mean,zip(*(cases[k+seed][m] for seed in ('42','17','73')))))
def delta(a,b,m):
    diffs=defaultdict(list)
    details=[]
    for left,right,row in zip(vector(a,m),vector(b,m),tr if m=='ranking' else dev,strict=True):
        diffs[row['family']].append(left-right)
        if left!=right:details.append(dict(row,delta=left-right))
    assert len(diffs)==15 and all(len(v)==8 for v in diffs.values())
    val=[st.mean(d) for d in diffs.values()]
    rng=random.Random(701)
    draws=sorted(sum(rng.choices(val,k=15))*100/15 for _ in range(10000))
    return dict(delta_pp=100*st.mean(val),interval=[draws[249],draws[9749]],changed=details)
analysis={a+'-'+b:{m:delta(a,b,m) for m in ['ranking','binary']} for a,b in [('A','E1'),('B','E1'),('B','A')]}
write('paired.json',analysis)
write('summary.json',metrics)
assert sha(Path('tools/e2/fit.py'))==par['fit_sha']
files=[*Path('tools/e2').glob('*.*'),*p.glob('*.json'),Path('planning/e2/schedule.py'),Path('planning/phase4/minilm-en-v4/manifest.json'),Path('results/e1/lock.json')]
write('manifest.json',{f.as_posix():sha(f) for f in sorted(files) if f.name!='manifest.json' or f.parent!=p})
for k,x in metrics.items():print(k,x['int8_rank'],x['correct'],x['int8_errors_train'],x['session']['hits'],x['session']['wrong'])
for k,x in analysis.items():print(k,[(m,a['delta_pp'],a['interval']) for m,a in x.items()])
