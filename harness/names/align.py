import os
import re,sys,collections,json
S=os.environ["QC_NAMES_DIR"]+"/"  # holds old.txt and new.txt
def load(f):
    d=collections.OrderedDict()
    for b in re.split(r'^class ',open(f,encoding='utf-8').read(),flags=re.M)[1:]:
        L=b.rstrip('\n').split('\n'); n,par=L[0].split(' : ',1) if ' : ' in L[0] else (L[0].rstrip(' :'),'')
        n=n.split('|')[1]; F=[];Me=[]
        for l in L[1:]:
            if l.startswith('  field '): t,x=l[8:].rsplit(' ',1); F.append((x,t,()))
            else:
                m=re.match(r'  method (.*?) ([^ ]+)\((.*)\)$',l)
                if not m: m=re.match(r'  method (.*) (\S+)\((.*)\)$',l)
                a=[];dep=0;cur=''
                for ch in m[3]:
                    if ch in '<[(' : dep+=1
                    if ch in '>])' : dep-=1
                    if ch==',' and dep==0: a.append(cur.strip());cur=''
                    else: cur+=ch
                if cur.strip(): a.append(cur.strip())
                Me.append((m[2],m[1],tuple(a)))
        d[n]=dict(parent=par,f=F,m=Me)
    return d
O=load(S+'old.txt');N=load(S+'new.txt')
tm={}  # old type->new
obf=lambda s:bool(re.fullmatch(r'[a-z]{1,4}',re.split(r'[./]',s)[-1]))
def canon(t,new):
    t=t.replace('/','.').replace('System.Single','float').replace('T[]','T[]')
    t=re.sub(r'`\d+','',t)
    if not new: t=re.sub(r'[\w.+<>]*?(QuadrillionCarrots\.[\w.]+)',lambda m:m[0] if m[1] not in tm2 else m[0].replace(m[1],tm2[m[1]]),t)
    return t.replace(' ','')
def isg(n): return bool(re.search(r'<|^\.',n))
def sim(a,b):
    na,nb=a[0],b[0]
    s=0
    if na==nb: s+=6 
    elif not obf(nb): 
        if nb in names_old_cur or na in names_new_cur: return -9
        s-=3
    ta=[canon(x,0) for x in (a[1],)+a[2]]; tb=[canon(x,1) for x in (b[1],)+b[2]]
    if ta==tb: s+=4+.3*len(ta)
    else:
        eq=sum(x==y for x,y in zip(ta,tb)); s+= 3*eq/max(len(ta),len(tb))-1.8-abs(len(ta)-len(tb))*.4
        if ta[0]!=tb[0]: s-=.8
    return s
def align(A,B):
    global names_old_cur,names_new_cur
    names_old_cur={x[0] for x in A};names_new_cur={x[0] for x in B}
    n,m=len(A),len(B);D=[[0]*(m+1) for _ in range(n+1)];W=[[0]*(m+1) for _ in range(n+1)];g=-.3
    for i in range(1,n+1): D[i][0]=i*g;W[i][0]=1
    for j in range(1,m+1): D[0][j]=j*g;W[0][j]=2
    for i in range(1,n+1):
        for j in range(1,m+1):
            c=[(D[i-1][j-1]+sim(A[i-1],B[j-1]),0),(D[i-1][j]+g,1),(D[i][j-1]+g,2)]
            D[i][j],W[i][j]=max(c,key=lambda x:(x[0],-x[1]))
    P=[];i,j=n,m
    while i or j:
        w=W[i][j]
        if i and j and w==0: P.append((A[i-1],B[j-1]));i-=1;j-=1
        elif w==1: P.append((A[i-1],None));i-=1
        else: P.append((None,B[j-1]));j-=1
    return P[::-1]
for n in O:
    if n in N: tm[n]=n
votes=collections.defaultdict(collections.Counter)
for it in range(5):
    tm2={k.replace('/','.'):v.replace('/','.') for k,v in tm.items() if k!=v}
    votes.clear()
    for o,n in list(tm.items()):
        for k in 'fm':
            for a,b in align(O[o][k],N[n][k]):
                if a and b and (a[0]==b[0] or len(a[2])==len(b[2])):
                    for x,y in zip((a[1],)+a[2],(b[1],)+b[2]):
                        X=re.findall(r'QuadrillionCarrots\.[\w./]+',x);Y=re.findall(r'QuadrillionCarrots\.[\w./]+',y)
                        if len(X)==len(Y):
                            for p,q in zip(X,Y):
                                if p!=q: votes[p.replace('/','.')][q.replace('/','.')]+=3 if a[0]==b[0] else 1
    byd={k.replace('/','.'):k for k in O};bydn={k.replace('/','.'):k for k in N}
    new=0
    for p,c in votes.items():
        if p in byd and byd[p] not in tm:
            q=c.most_common(1)[0][0]
            if q in bydn and bydn[q] not in tm.values(): tm[byd[p]]=bydn[q];new+=1
    for o in O:  # nested of mapped
        if o not in tm and '/' in o:
            p,c=o.rsplit('/',1)
            if p in tm and tm[p]+'/'+c in N and '<>c__' not in c: tm[o]=tm[p]+'/'+c;new+=1
    if not new: break
if __name__=='__main__':
    for k,v in tm.items():
        if k!=v: print(k,'->',v)
    print('unmapped',[o for o in O if o not in tm and '/' not in o and '<' not in o][:60])
    for c in sys.argv[1:]:
        o=[k for k in O if k.split('.')[-1]==c][0]
        print('#####',o,tm.get(o))
        for k in 'fm':
            for a,b in align(O[o][k],N[tm[o]][k]):
                f=lambda x: '-' if x is None else x[0]+'('+','.join(re.sub(r'[\w]+\.','',t) for t in x[2])+'):'+re.sub(r'\w+\.','',x[1])
                if not(a and b and a==b): print('  ',f(a).ljust(75),f(b))
