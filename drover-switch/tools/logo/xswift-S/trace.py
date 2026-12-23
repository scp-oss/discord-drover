# Векторная обводка S из логотипа X Swift: поле «белизны» -> изолиния 0.5 (marching squares) -> упрощение -> кривые Безье.
import numpy as np, subprocess, sys
src=sys.argv[1]
raw=subprocess.run(['magick',src,'-depth','8','rgba:-'],capture_output=True,check=True).stdout
a=np.frombuffer(raw,np.uint8).reshape(512,512,4).astype(float)/255
mn=a[...,:3].min(2)
def gblur(m,s):
    r=max(1,int(3*s)); k=np.exp(-(np.arange(-r,r+1)**2)/(2*s*s)); k/=k.sum()
    p=np.pad(m,((r,r),(0,0)),mode='edge'); m=np.apply_along_axis(lambda c:np.convolve(c,k,'valid'),0,p)
    p=np.pad(m,((0,0),(r,r)),mode='edge'); return np.apply_along_axis(lambda c:np.convolve(c,k,'valid'),1,p)
me=a[...,:3].mean(2); core=(me>float(sys.argv[3]) if len(sys.argv)>3 else me>0.80).astype(float)
# ядро чуть шире (край S в оригинале ~ на 1.5 px снаружи порога 0.8)
f=gblur(core,1.2); lvl=float(sys.argv[2]) if len(sys.argv)>2 else 0.35
# marching squares: отрезки изолинии
segs=[]
def interp(p1,p2,v1,v2):
    t=(lvl-v1)/(v2-v1); return (p1[0]+t*(p2[0]-p1[0]), p1[1]+t*(p2[1]-p1[1]))
H,W=f.shape
for y in range(H-1):
    for x in range(W-1):
        v=[f[y,x],f[y,x+1],f[y+1,x+1],f[y+1,x]]
        c=sum(1<<i for i in range(4) if v[i]>lvl)
        if c in (0,15): continue
        P=[(x,y),(x+1,y),(x+1,y+1),(x,y+1)]
        E=[]
        for i in range(4):
            j=(i+1)%4
            if (v[i]>lvl)!=(v[j]>lvl): E.append(interp(P[i],P[j],v[i],v[j]))
        if len(E)==2: segs.append((E[0],E[1]))
        elif len(E)==4: segs.append((E[0],E[1])); segs.append((E[2],E[3]))
# склейка в контуры
from collections import defaultdict
key=lambda p:(round(p[0],3),round(p[1],3))
adj=defaultdict(list)
for i,(p,q) in enumerate(segs): adj[key(p)].append(i); adj[key(q)].append(i)
used=[False]*len(segs); loops=[]
for i in range(len(segs)):
    if used[i]: continue
    used[i]=True; p,q=segs[i]; loop=[p,q]; cur=q
    while True:
        nxt=None
        for j in adj[key(cur)]:
            if not used[j]: nxt=j; break
        if nxt is None: break
        used[nxt]=True; a1,b1=segs[nxt]; cur=b1 if key(a1)==key(cur) else a1; loop.append(cur)
    loops.append(loop)
loops.sort(key=len,reverse=True); L=np.array(loops[0])
print('loops',[len(l) for l in loops[:4]],file=sys.stderr)
def rdp(pts,eps):
    if len(pts)<3: return pts
    a_,b_=pts[0],pts[-1]; d=b_-a_; n=np.hypot(*d) or 1
    q=pts-a_; dist=np.abs(d[0]*q[:,1]-d[1]*q[:,0])/n; i=int(np.argmax(dist))
    if dist[i]>eps: return np.vstack([rdp(pts[:i+1],eps)[:-1],rdp(pts[i:],eps)])
    return np.vstack([a_,b_])
k=int(np.argmax(np.hypot(*(L-L[0]).T)))
S=np.vstack([rdp(L[:k+1],0.6)[:-1],rdp(np.vstack([L[k:],L[:1]]),0.6)[:-1]])
# Catmull-Rom -> cubic Bezier (замкнутый)
n=len(S); d=f"M{S[0][0]:.1f} {S[0][1]:.1f}"
for i in range(n):
    p0,p1,p2,p3=S[i-1],S[i],S[(i+1)%n],S[(i+2)%n]
    c1=p1+(p2-p0)/6; c2=p2-(p3-p1)/6
    d+=f" C{c1[0]:.1f} {c1[1]:.1f} {c2[0]:.1f} {c2[1]:.1f} {p2[0]:.1f} {p2[1]:.1f}"
print(d+" Z")
print('points',n,file=sys.stderr)
