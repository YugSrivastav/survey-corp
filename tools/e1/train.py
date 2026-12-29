from head import *
from collections import Counter
import time,platform
OUT.mkdir(parents=True,exist_ok=True)
if (OUT/'lock.json').exists():raise SystemExit('Frozen run. Use a new results directory.')
start=time.perf_counter()
verify()
import numpy as np, sklearn,psutil,onnxruntime
from sklearn.linear_model import LogisticRegression
from sklearn.model_selection import GroupKFold
from sklearn.metrics import f1_score
from sklearn.preprocessing import StandardScaler
rows=read(DATA/'train-pairs.jsonl')
idx=read(DATA/'pair-index.jsonl')
assert len(rows)==len(idx)==2643
families=np.array([r['family'] for r in idx])
labels=np.array([x['label'] for x in rows])
encoder=FrozenTextEncoder('int8',enable_cache=True,cache_max_entries=4096)
assert encoder.session
t=time.perf_counter()
X=[]
for x in rows:
    f,sim=encoder.encode_pair_uncached_exact(x['goal'],x['topic'])
    X.append(features(x,f,'interaction'))
X=np.asarray(X)
t1=time.perf_counter()
def fit(X,y,groups,c):
    counts=Counter(zip(groups,y))
    # Equal weight per class and family within a class.
    w=np.array([1/counts[g,k] for g,k in zip(groups,y)])
    for k in (0,1):w[y==k]*=len(y)/(2*w[y==k].sum())
    scale=StandardScaler().fit(X,sample_weight=w)
    lr=LogisticRegression(C=c,max_iter=1000,tol=1e-8).fit(scale.transform(X),y,sample_weight=w)
    weight=lr.coef_[0]/scale.scale_
    bias=lr.intercept_[0]-scale.mean_@weight
    assert np.allclose(X@weight+bias,lr.decision_function(scale.transform(X)))
    return weight,bias
folds=list(GroupKFold(5,shuffle=True,random_state=741).split(X,labels,families))
summary=[]
for name,n in [('cos',1),('compact',6),('distance',9),('interaction',393)]:
    for c in [0.001,0.01,0.1,1.0,10.0]:
        scores=np.zeros(len(X))
        for tr,va in folds:
            assert set(families[tr]).isdisjoint(families[va])
            w,b=fit(X[tr,:n],labels[tr],families[tr],c)
            scores[va]=X[va,:n]@w+b
        summary.append(dict(features=name,n=n,C=c,macro_f1=float(f1_score(labels,scores>=0,average='macro'))))
# Prefer the smallest head within 0.3 percentage points of the best grouped OOF result.
best=max(r['macro_f1'] for r in summary)
winner=min((r for r in summary if r['macro_f1']>=best-.003),key=lambda r:(r['n'],-r['macro_f1']))
w,b=fit(X[:,:winner['n']],labels,families,winner['C'])
head=dict(features=winner['features'],weights=w.tolist(),bias=float(b),positive='relevant',threshold_logit=0)
dump('e1.json',head)
assert np.allclose([logit(head,x,encoder.encode_pair_uncached_exact(x['goal'],x['topic'])[0]) for x in rows],X[:,:winner['n']]@w+b)
dump('training.json',dict(winner=winner,cv=summary,rows=len(rows),families=len(set(families)),unique_forwards=encoder.stats.forward_calls,
    embedding_s=t1-t,fit_and_validation_s=time.perf_counter()-t1,total_s=time.perf_counter()-start,cpu_s=time.process_time(),
    peak_working_mib=psutil.Process().memory_info().peak_wset/2**20,python=platform.python_version(),numpy=np.__version__,sklearn=sklearn.__version__,ort=onnxruntime.__version__))
dump('lock.json',{str(p):sha(p) for p in [DATA/'manifest.json',DEV/'manifest.json',OUT/'e1.json',OUT/'training.json',Path(__file__),Path('tools/e1/head.py'),Path('tools/phase4d/core/encoder.py'),Path('tools/phase4d/core/runner.py'),Path('tools/phase4d/config.json'),*map(Path,obj(Path('results/browser-hard-v1/frozen.json')))]})
print(winner)
