import json,random,hashlib,collections as c
from pathlib import Path
d=Path('results/browser-depth-v1/run01')
b=Path('planning/phase4/browser-depth-v1')
def read(f):return json.loads(f.read_text())
def lines(f):return list(map(json.loads,f.read_text(encoding='utf8').splitlines()))
scores={Path(k).stem:v for k,v in read(d/'lock.scores.json').items()}
blind={s['Id']:s for s in lines(b/'blind.jsonl')}
costs=read(d/'costs.json')
table={};audit={}
for name,s in scores.items():
 assert hashlib.sha256((d/(name+'.jsonl')).read_bytes()).hexdigest()==read(d/'lock.json')['files'][str((d/(name+'.jsonl')).resolve())]
 trace=lines(d/(name+'.trace.jsonl'))
 assert [{k:r[k] for k in ('id','minute','event')} for r in trace]==lines(d/(name+'.jsonl'))
 group=c.defaultdict(list)
 miss=c.Counter();details=[]
 for x in s['ledger']:
  group[x['group']].append(x['metrics'])
  if x['errors']:print(name,'wrong',blind[x['id']]['Goal'],x['errors'])
  for w in x['missed']:
   assert w['event']=='Remind'
   rows=[r for r in trace if r['id']==x['id'] and w['start']<=r['minute']<=w['end']]
   u=[r for r in rows if r['semantic']=='unrelated']
   ripe=[r for r in u if r['off_goal_min']>=20]
   why='no unrelated' if not u else 'short clock' if not ripe else 'no proposal' if not any(r['proposal']=='Remind' for r in ripe) else 'veto'
   miss[why]+=1;details.append(dict(id=x['id'],window=w,reason=why))
 audit[name]=dict(missed=details,counts=miss)
 table[name]={g:[sum(x.get(k,0) for x in a) for k in ('hits','wrong','clean')]+[int(all(x['clean'] for x in a))] for g,a in group.items()}
 t=costs[name]
 print(name,[(k,s[k].get('Remind',0),s[k]['pairs'],s[k]['clean'],s[k]['required']) for k in ['intent','transitions']],miss,t['int8_stats']['forward_calls'],t['p95_ms'],t['cpu_s'])
rng=random.Random(20261229)
draws=[rng.choices(range(1,33),k=32)+rng.choices(range(33,49),k=16) for _ in range(10000)]
diffs={}
for a,bname in [('C42-Full','E1-CRT'),('C42-CRT','E1-CRT'),('C42-Full','C42-CRT'),('E1-Full','E1-CRT'),('C42-Full','E1-Full')]:
 res={}
 for i,label in enumerate(('hits','wrong','clean','pairs')):
  diff={g:table[a][g][i]-table[bname][g][i] for g in range(1,49)}
  samples=sorted(sum(diff[g] for g in seq) for seq in draws)
  res[label]=[sum(diff.values()),samples[249],samples[9749]]
 diffs[a+' vs '+bname]=res
 print(a,bname,res)
 if a=='C42-Full' and bname=='E1-CRT':
  for x,y in zip(scores[a]['ledger'],scores[bname]['ledger']):
   if x['metrics'].get('hits',0)!=y['metrics'].get('hits',0):print('change',x['metrics'].get('hits',0),x['id'],blind[x['id']]['Goal'])
(d/'analysis.json').write_text(json.dumps(dict(bootstrap=diffs,audit=audit),indent=2))
