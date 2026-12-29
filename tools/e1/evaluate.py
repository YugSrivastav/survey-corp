from head import *
from collections import defaultdict,Counter
import random
from score_isolated import score_predictions
verify()
for p,h in obj(OUT/'lock.json').items():assert sha(Path(p))==h,p
enc=FrozenTextEncoder('int8',enable_cache=True)
head=obj(OUT/'e1.json')
pred=[]
for split in ['development','calibration']:
    p=DEV/(split+'.jsonl')
    assert sha(p)==obj(DEV/'manifest.json')['sha256'][p.name]
    for x in read(p):
        f,sim=enc.encode_pair_uncached_exact(x['goal'],x['topic'])
        pred.append(dict(**x,E0=baseline(enc,f),E1=logit(head,x,f),cosine=sim-.16,partition=split))
(OUT/'semantic.jsonl').write_text(''.join(json.dumps(x)+'\n' for x in pred))
def metrics(rows,name):
    binary=[r for r in rows if r['relation']!='uncertain']
    y=lambda r:r['relation']=='relevant'
    correct=lambda r:(r[name]>=0)==y(r)
    tp=sum(y(r) and correct(r) for r in binary)
    tn=sum(not y(r) and correct(r) for r in binary)
    fp=sum(not y(r) and not correct(r) for r in binary)
    fn=len(binary)-tp-tn-fp
    groups=defaultdict(list);contrast=defaultdict(list)
    for r in binary:
        groups[r['goal']].append(r)
        contrast[r['family'],r['topic']].append(r)
    wins=[sum(p[name]>n[name] for p in g if y(p) for n in g if not y(n)) for g in groups.values()]
    assert all(len(g)==2 and sum(map(y,g))==1 for g in contrast.values())
    return dict(correct=tp+tn,n=len(binary),macro_f1=tp/(2*tp+fn+fp)+tn/(2*tn+fn+fp),false_unrelated=fn,false_aligned=fp,
        reversal_pairs=sum(all(map(correct,g)) for g in contrast.values()),rank_wins=sum(wins),full_goals=wins.count(4),
        ambiguous_called_unrelated=sum(r['relation']=='uncertain' and r[name]<0 for r in rows))
summary={}
for split in ['development','calibration','pooled']:
    rows=[r for r in pred if split=='pooled' or r['partition']==split]
    summary[split]={k:metrics(rows,k) for k in ['E0','E1','cosine']}
diff=Counter()
for r in pred:
    if r['relation']=='uncertain':continue
    y=r['relation']=='relevant'
    diff[r['family']]+=int((r['E1']>=0)==y)-int((r['E0']>=0)==y)
rng=random.Random(741)
deltas=sorted(sum(rng.choices(list(diff.values()),k=len(diff)))/240 for _ in range(10000))
summary['family_bootstrap_accuracy_gain_95']=[deltas[249],deltas[9749]]
print(summary)
dump('scores.json',summary)
sessions=read(BASE/'browser-hard-v1/blind.jsonl')
key={k['id']:k for k in read(BASE/'browser-hard-v1/key.jsonl')}
out={}
for variant in ['H4','I4']:
    for name in ['E0','E1']:
        tag=name+'-'+variant
        if variant=='H4':rows=read(OUT/(tag+'.jsonl'))
        else:
            from core.runner import run_variant
            model=FrozenTextEncoder('int8',enable_cache=True) if name=='E0' else Candidate(enable_cache=True)
            rows,_=run_variant(variant,sessions,obj(Path('tools/phase4d/config.json')),FrozenTextEncoder('lr'),model)
        if name=='E0':
            ref=read(Path('results/phase4d')/(variant+'-predictions.jsonl'))
            assert all(all(a[k]==b[k] for k in ['id','minute','event','semantic','mini']) for a,b in zip(rows,ref,strict=True))
        score,ledger=score_predictions(rows,sessions,key)
        out[tag]={k:v for k,v in score.items() if not k.startswith('group')}
        dump(tag+'-ledger.json',ledger)
print(out)
dump('sessions.json',out)
