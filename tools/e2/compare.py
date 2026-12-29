"""Use the original E1 runtime for the matched secondary evaluation."""
from pathlib import Path
import sys,json,hashlib,random
sys.path.insert(0,'tools/e1')
from head import features,logit,verify,sha,read,obj,DATA,DEV,FrozenTextEncoder,Candidate
import numpy as np,onnxruntime as ort
from sklearn.linear_model import LogisticRegression
from sklearn.preprocessing import StandardScaler
from sklearn.metrics import f1_score
from collections import Counter,defaultdict
from core.runner import run_variant
from score_isolated import score_predictions
out=Path('results/e2/pilot')
w=Path('.tools/e2-checkpoints')
verify()
for f,h in obj(Path('results/e1/lock.json')).items():assert sha(Path(f))==h
def save(name,o):(out/name).write_text(json.dumps(o,indent=2,allow_nan=False)+'\n',encoding='utf8')
def use_graph(enc,tag,kind):
    path=Path('.tools/models')/('model_quint8_avx2.onnx' if kind=='int8' else 'model.onnx') if tag=='E1' else w/(tag+'-'+kind+'.onnx')
    if tag!='E1':assert sha(path)==obj(out/(tag+'-export.json'))['artifacts'][kind]['sha256']
    opt=ort.SessionOptions();opt.intra_op_num_threads=2;opt.inter_op_num_threads=1
    opt.add_session_config_entry('session.intra_op.allow_spinning','0')
    enc.session=ort.InferenceSession(str(path),opt,providers=['CPUExecutionProvider'])
    enc.clear_cache()
train=read(DATA/'train-pairs.jsonl')
y=np.array([r['label'] for r in train])
groups=np.array([r['family'] for r in read(DATA/'pair-index.jsonl')])
dev=read(DEV/'development.jsonl')
test=read(DEV/'development-triplets.jsonl')
trip=read(DATA/'train-triplets.jsonl')
ch={x['id']:x for x in read(DEV/'continuity-key.jsonl')}
counts=Counter(zip(groups,y))
wt=np.array([1/counts[g,k] for g,k in zip(groups,y)])
for k in [0,1]:wt[y==k]*=len(y)/(2*wt[y==k].sum())
sessions=read(Path('planning/phase4/browser-hard-v1/blind.jsonl'))
keys={x['id']:x for x in read(Path('planning/phase4/browser-hard-v1/key.jsonl'))}
summary={}
for tag in (['A17','B17','A73','B73'] if '--extra' in sys.argv else ['E1','A42','B42']):
    enc=Candidate(enable_cache=True,cache_max_entries=4096)
    result={}
    for prec in ['fp32','int8']:
        use_graph(enc,tag,prec)
        def feat(a,b):return enc.encode_pair_uncached_exact(a,b)
        def gap(r):return feat(r['anchor'],r['positive'])[1]-feat(r['anchor'],r['negative'])[1]
        delta=np.array([gap(r) for r in test])
        con=defaultdict(dict)
        for x in read(DEV/'continuity-inputs.jsonl'):
            k=ch[x['id']]
            con[k['group']][k['expected']]=feat(x['prior'],x['next'])[1]
        result[prec]=dict(rank=int(sum(delta>0)),mean=float(delta.mean()),continuity=sum(v['continue']>v['switch'] for v in con.values()))
        if prec=='fp32':
            ref=obj(out/'parity.json')['baseline'] if tag=='E1' else obj(out/(tag+'.json'))['270']
            error=float(max(abs(delta-np.asarray(ref['gaps']))))
            assert error<1e-4,error
            result[prec]['max_gap_error']=error
            previous=delta
        else:
            result[prec]['changed_rankings']=int(sum((previous>0)!=(delta>0)))
            result[prec]['full_goals']=int(sum(min(delta[i] for i,r in enumerate(test) if r['anchor']==g)>0 for g in set(r['anchor'] for r in test)))
    def X(rows):
        return np.array([features(x,feat(x['goal'],x['topic'])[0],'compact') for x in rows])
    mat=X(train)
    scale=StandardScaler().fit(mat,sample_weight=wt)
    lr=LogisticRegression(C=10.0,max_iter=1000,tol=1e-8).fit(scale.transform(mat),y,sample_weight=wt)
    weight=lr.coef_[0]/scale.scale_
    head=dict(features='compact',weights=weight.tolist(),bias=float(lr.intercept_[0]-scale.mean_@weight),positive='relevant',threshold_logit=0)
    if tag=='E1':
        print('Reference coefficients',head,flush=True)
        assert np.allclose(enc.head['weights'],weight) and np.isclose(enc.head['bias'],head['bias'])
    save(tag+'-head.json',head)
    old=X(dev)@np.array(enc.head['weights'])+enc.head['bias']
    pred=X(dev)@weight+head['bias']
    save(tag+'-dev.json',[dict(id=x['id'],logit=float(z),old_head=float(o)) for x,z,o in zip(dev,pred,old)])
    truth=np.asarray([r['relation'] for r in dev])
    for name,scores in [('frozen',old),('refit',pred)]:
        eligible=truth!='uncertain'
        result[name]=dict(correct=int(sum((scores[eligible]>=0)==(truth[eligible]=='relevant'))),
            macro_f1=float(f1_score(truth[eligible]=='relevant',scores[eligible]>=0,average='macro')),
            useful_rejected=int(sum((truth=='relevant')&(scores<0))),unrelated_accepted=int(sum((truth=='unrelated')&(scores>=0))),
            ambiguous_rejected=int(sum((truth=='uncertain')&(scores<0))))
    train_delta=np.array([gap(r) for r in trip])
    result['train_wrong']=int(sum(train_delta<0))
    result['train_active']=int(sum(train_delta<.10))
    enc.cache_max_entries=256
    enc.head=head
    rows,stats=run_variant('H4',sessions,obj(Path('tools/phase4d/config.json')),FrozenTextEncoder('lr'),enc)
    totals,_=score_predictions(rows,sessions,keys)
    result['H4_legacy_action_diagnostic']={k:totals.get(k,0) for k in ['hits','wrong','Remind','quiet_ok','clean','pairs','mini']}
    result['H4_legacy_action_diagnostic']['forwards']=stats['int8_stats']['forward_calls']
    if tag=='E1':assert result['refit']['correct']==94 and totals['hits']==16 and totals['wrong']==0
    summary[tag]=result
    save('extra.json' if '--extra' in sys.argv else 'comparison.json',summary)
    print(tag,result,flush=True)
