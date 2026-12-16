import os
src0=open(os.path.join(os.path.dirname(os.path.abspath(__file__)),"used.py")).read()
import io,contextlib
with contextlib.redirect_stdout(io.StringIO()): exec(src0)
tm['QuadrillionCarrots.WorldSaveId']='QuadrillionCarrots.bf'
for pre in ('QuadrillionCarrots.AI.RobotStates.','QuadrillionCarrots.AI.MandragoraStates.'):
    a=[k for k in O if k.startswith(pre) and '/' not in k]; b=[k for k in N if k.startswith(pre) and '/' not in k]
    assert len(a)==len(b),pre
    for x,y in zip(a,b):
        assert tm.get(x,y)==y,(x,y,tm.get(x)); 
        assert len(O[x]['f'])-len(N[y]['f']) in range(-6,7); tm[x]=y
# hand-checked where order alone can't tell: (class, old method, old args) -> new method
FIX={('QuadrillionCarrots.Field','AddPulled',1):'wl',('QuadrillionCarrots.Field','RemovePulled',0):'wm',
     ('QuadrillionCarrots.SaveService','TryReadWorldAsync',0):'bod'}
used={o for o,_,_ in seen}|{'QuadrillionCarrots.StatInt','QuadrillionCarrots.StatIntMax','QuadrillionCarrots.WorldSaveId','QuadrillionCarrots.Beacon'}
out=['# Game build 27417433 (2026-12-15): the names the mod uses -> what this build calls them.','# c <class> <name now> | m <class> <method> <name now> <parameter types now>']
for k,v in tm.items():
    if k!=v and '/' not in k: out.append(f'c {k} {v}')
for o in sorted(used):
    if o not in tm: continue
    al.pop(o,None)
    rows=[]
    for a,b in aligned(o)['m']:
        if not a: continue
        f=FIX.get((o,a[0],len(a[2])))
        if f: b=[x for x in N[tm[o]]['m'] if x[0]==f][0]
        elif b and b[0] in [v for (c,_,_),v in FIX.items() if c==o]: continue
        if b and a[0]!=b[0] and '<' not in a[0] and not a[0].startswith('.'):
            assert obf(b[0]) ,(o,a,b)
            rows.append(f"m {tm[o]} {a[0]} {b[0]} {';'.join(x.replace(' ','') for x in b[2])}".rstrip())
    out+=rows
open('src/qcmp/names.txt','w',newline='\n').write('\n'.join(out)+'\n'); print(len(out)); print('\n'.join(x for x in out if 'Field AddP' in x or 'Read' in x or 'RobotStates' in x))
