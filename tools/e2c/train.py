from pathlib import Path
import sys
sys.path.insert(0,'tools/e2')
import fit,export,inspect
dest=Path('results/e2c')
fit.out=export.P=dest
# Reuse the original training function with narrowly checked substitutions so the pilot stays locked.
s=inspect.getsource(fit.main)
def change(old,new):
    global s
    assert s.count(old)==1,old
    s=s.replace(old,new)
change("for arm in ('A','B'):","for arm in ('C',):")
change("for epoch in (1,2):","for epoch in (1,):")
change("baseline=evaluate()", """baseline=evaluate()
    block.eval()
    with torch.no_grad():
        teacher=torch.cat([lookup(list(range(i,min(i+64,len(traintexts))))) for i in range(0,len(traintexts),64)])
        a,p,n=teacher[torch.tensor([[pos[r[k]] for k in ('anchor','positive','negative')] for r in triples])].unbind(1)
        hard=((a*(p-n)).sum(-1)<=0).int().tolist()
        dump('mining.json',dict(count=sum(hard),lines=[i+1 for i,h in enumerate(hard) if h]))
    print('hard',sum(hard),flush=True)""")
change("total=sum(w for i,w in batch)","batch=[(i,w*(1+hard[i-1])) for i,w in batch]\n                    total=sum(w for i,w in batch)")
change("loss=(loss*torch.tensor", """loss=loss+.5*(1-(v*teacher[ix].view_as(v)).sum(-1)).mean(-1)
                        loss=(loss*torch.tensor""")
change("fit_sha=sha(Path(__file__))","fit_sha=sha(Path(__file__)),experiment_sha=sha(Path('tools/e2c/train.py'))")
(dest/'effective_fit.py').write_text(s)
exec(compile(s,'effective_fit.py','exec'),fit.__dict__)
fit.main()
for tag in ['C42','C17','C73']:
    fit.dump(tag+'-export.json',export.update(tag))
