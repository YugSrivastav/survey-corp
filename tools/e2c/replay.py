import sys,json
from pathlib import Path
sys.path.insert(0,'tools/e1_hybrid')
from run_e1_hybrid import run_hybrid_variant,RUN_DIR
from reproduce_and_calibrate import fit_platt
from collections import Counter
s=Path('tools/e2/compare.py').read_text()
exec(s[:s.index('for tag in ([')])
pilot=out
dest=Path('results/e2c')
config=obj(Path('tools/phase4d/config.json'))
fixed=obj(RUN_DIR/'calibration_artifact.json')
def audit(rows):
    result={}
    for id,k in keys.items():
        for win in k['windows']:
            if win['event']!='Remind':continue
            r=[x for x in rows if x['id']==id and win['start']<=x['minute']<=win['end']]
            assert r
            u=[x for x in r if x['semantic']=='unrelated']
            ripe=[x for x in u if x.get('off_goal_min',0)>=20]
            result[id]=('hit' if any(x['event']=='Remind' for x in r) else
             'no_route' if not any(x['mini'] for x in r) else
             'no_unrelated' if not u else 'clock_short' if not ripe else
             'no_proposal' if not any(x['raw']=='Remind' for x in ripe) else 'veto')
    assert len(result)==24
    return result
ref={}
for tag in ['E1','A42','B42','C42','A17','B17','C17','A73','B73','C73']:
    out=dest if tag.startswith('C') else pilot
    enc=Candidate(enable_cache=True)
    use_graph(enc,tag,'int8')
    enc.head=obj(out/(tag+'-head.json'))
    out=dest
    lr=FrozenTextEncoder('lr')
    def score(x):
        enc.clear_cache()
        return logit(enc.head,x,enc.encode_pair_uncached_exact(x['goal'],x['topic'])[0])
    calrows=[x for x in read(DEV/'calibration.jsonl') if x['relation']!='uncertain']
    a,b=fit_platt(list(map(score,calrows)),[int(x['relation']=='relevant') for x in calrows])
    if tag=='E1':assert abs(fixed['platt_a']-a)<1e-6 and abs(fixed['platt_b']-b)<1e-6
    cal=dict(platt_a=a,platt_b=b,t_unrelated=.25,t_relevant=.35)
    data=obj((dest if tag.startswith('C') else pilot)/(tag+'-dev.json'))
    states=Counter()
    for x,z in zip(dev,data,strict=True):
        assert x['id']==z['id']
        p=1/(1+np.exp(-a*z['logit']-b))
        states[x['relation']+'-'+('unrelated' if p<=.25 else 'relevant' if p>=.35 else 'hold')]+=1
    summary[tag]=dict(cal=cal,dev=states)
    for mode in ['H4','CRT']+(['Always','Override'] if tag in ('E1','C42') else []):
        if mode=='H4':rows,stats=run_variant('H4',sessions,config,lr,enc)
        else:rows,stats=run_hybrid_variant(mode,sessions,config,cal,lr,enc,'calibrated',True,True,mode=='Override',mode=='Always')
        totals,_=score_predictions(rows,sessions,keys)
        assert len(rows)==493
        if tag=='E1':ref[mode]=rows
        delta=Counter()
        for x,z in zip(rows,ref[mode],strict=True):
            assert (x['id'],x['minute'])==(z['id'],z['minute'])
            for field in ['mini','raw','semantic','event','off_goal_min']:
                delta[field]+=int(x.get(field)!=z.get(field))
        auditrows=audit(rows)
        counts=Counter(auditrows.values())
        assert counts['hit']==totals['Remind']
        record={k:totals.get(k,0) for k in ['hits','wrong','Remind','quiet_ok','clean','pairs','mini','early','late']}
        record['forwards']=stats['int8_stats']['forward_calls']
        if tag=='E1' and mode in ('H4','CRT'):
            assert (record['hits'],record['wrong'],record['forwards'])==((16,0,122) if mode=='H4' else (21,2,433)),record
        summary[tag][mode]=dict(**record,counts=counts,delta=delta,windows=auditrows,stats=stats)
        save(tag+'-'+mode+'.json',rows)
        print(tag,mode,record,dict(counts),dict(delta),flush=True)
    save('diagnostics.json',summary)
