import json,random,statistics as st,hashlib
from pathlib import Path
from collections import defaultdict
d=Path('results/e2c')
p=Path('results/e2/pilot')
def get(x):return json.loads(x.read_text(encoding='utf8'))
def sha(x):return hashlib.sha256(x.read_bytes()).hexdigest()
for f,h in get(p/'manifest.json').items():assert sha(Path(f))==h,f
r=get(d/'diagnostics.json')
comp=get(d/'comparison.json')|get(p/'comparison.json')|get(p/'extra.json')
assert len(r)==len(comp)==10
dev=[json.loads(x) for x in Path('planning/phase4/minilm-en-v1/development.jsonl').read_text(encoding='utf8').splitlines()]
keys={v['id']:v['windows'] for v in map(json.loads,Path('planning/phase4/browser-hard-v1/key.jsonl').read_text(encoding='utf8').splitlines())}
scores={}
for t,m in r.items():
 base=d if t.startswith('C') else p
 pred=get(base/(t+'-dev.json'))
 scores[t]={}
 for row,z in zip(dev,pred,strict=True):
  assert row['id']==z['id']
  if row['relation']!='uncertain':scores[t][row['id']]=int((z['logit']>=0)==(row['relation']=='relevant'))
 assert sum(scores[t].values())==comp[t]['refit']['correct']
 print(t,comp[t]['train_wrong'],sum(scores[t].values()),m['CRT']['wrong'],m['CRT']['quiet_ok'],m['CRT']['delta']['semantic'],m['dev']['unrelated-unrelated'])
 for mode in ['H4','CRT']:
  assert {k for k,v in m[mode]['windows'].items() if v=='hit'}=={k for k,v in r['E1'][mode]['windows'].items() if v=='hit'}
 if t.startswith('C'):
  assert len(get(d/(t+'-steps.json')))==270
  for prec,f in get(d/(t+'-export.json'))['artifacts'].items():assert sha(Path('.tools/e2-checkpoints')/(t+'-'+prec+'.onnx'))==f['sha256']
  a=get(d/'E1-CRT.json')
  b=get(d/(t+'-CRT.json'))
  print([(x['id'],x['minute'],x['event'],y['event']) for x,y in zip(a,b) if x['event']!=y['event']])
  print('in-window changed',[(x['id'],x['minute']) for x,y in zip(a,b) if x['semantic']!=y['semantic'] and any(w['event']=='Remind' and w['start']<=x['minute']<=w['end'] for w in keys[x['id']])])
def avg(k,i):return st.mean(v[i] for t,v in scores.items() if t.startswith(k))
results={}
for k in 'ABC':
 g=defaultdict(list)
 for x in dev:
  i=x['id']
  if i in scores['E1']:g[x['family']].append(avg(k,i)-scores['E1'][i])
 assert len(g)==15 and all(len(v)==8 for v in g.values())
 z=list(map(st.mean,g.values()))
 rng=random.Random(701)
 a=sorted(st.mean(rng.choices(z,k=15))*100 for _ in range(10000))
 results[k]=[100*st.mean(z),a[249],a[9749]]
print(results)
(d/'paired.json').write_text(json.dumps(results,indent=2))
files=[x for folder in (Path('tools/e2c'),d,Path('tools/e1_hybrid')) for x in folder.iterdir() if x.is_file() and x.name!='manifest.json']+[p/'manifest.json',Path('tools/e2/compare.py')]
(d/'manifest.json').write_text(json.dumps({str(x):sha(x) for x in files},indent=2))

