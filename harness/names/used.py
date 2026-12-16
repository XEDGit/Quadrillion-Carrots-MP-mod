import os
import sys; sys.argv=['x']
exec(open(os.path.join(os.path.dirname(os.path.abspath(__file__)),"align.py")).read().split("if __name__")[0])
import glob
src={f:open(f,encoding='utf-8').read() for f in glob.glob('src/qcmp/*.cs') if 'Compat' not in f}
short=collections.defaultdict(list)
for k in O: short[re.split(r'[./]',k)[-1]].append(k)
var={}
for t in src.values():
    for v,n in re.findall(r'(\w+) = Il2Cpp\.Class\([^;]*?"(\w+)"\);',t): var[v]=n
    for v,n in re.findall(r'(\w+) = Il2Cpp\.Nested\(\w+, "([^"]+)"\)',t): var[v]=n
al={}
def aligned(o):
    if o not in al: al[o]={k:align(O[o][k],N[tm[o]][k]) for k in 'fm'}
    return al[o]
fmt=lambda x:x and f"{x[1]} {x[0]}({', '.join(x[2])})"
seen=set();unk=[];ren=0
for f,t in sorted(src.items()):
    for m in re.finditer(r'Il2Cpp\.(Method|FieldOffset|Field)\(((?:[^()]|\([^()]*\))*?), *"([^"]+)"(?:, *([^)]*))?\)',t):
        kind,v,n,rest=m.groups(); fn=re.split(r'[\\/]',f)[-1]
        c=var.get(v) or (re.findall(r'"(\w+)"\)$',v) or [None])[0]
        cand=[k for k in short.get(c,[]) if k in O]
        if not cand: 
            if not re.search(r'UnityEngine|Core\b|UI\b',v): unk.append((fn,v,n,rest))
            continue
        o=cand[0]
        if (o,n,rest) in seen: continue
        seen.add((o,n,rest))
        if o not in tm: print('CLASS UNMAPPED',o,n);continue
        ch=o; hits=[]
        while ch in O and not hits:
            hits=[(a,b) for a,b in aligned(ch)['m' if kind=='Method' else 'f'] if a and a[0]==n] if ch in tm else []
            if not hits:
                p=[k for k in short.get(O[ch]['parent'],[])]; ch=p[0] if p else None
        if kind=='Method' and rest and rest.isdigit(): hits=[h for h in hits if len(h[0][2])==int(rest)] or hits
        if not hits: print('NOT IN OLD',fn,o,n,rest);continue
        for a,b in hits:
            if b is None: print('GONE   ',fn,o,fmt(a));continue
            A=[canon(x,0) for x in (a[1],)+a[2]];B=[canon(x,1) for x in (b[1],)+b[2]]
            if A!=B: print('CHANGED',fn,o,fmt(a),' => ',fmt(b))
            elif a[0]!=b[0]: ren+=1
print('seen',len(seen),'renamed only',ren)
print('unresolved exprs');[print('  ',u) for u in unk]
