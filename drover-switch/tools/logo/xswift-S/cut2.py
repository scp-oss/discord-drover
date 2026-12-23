# X Swift logo -> (1) тот же логотип без концов плашки, торчащих из-под S; (2) чистый фон; (3) S отдельно (RGBA).
import numpy as np, subprocess, sys
src, out = sys.argv[1], sys.argv[2]; RAD=int(sys.argv[3]) if len(sys.argv)>3 else 60
def load(f):
    raw=subprocess.run(['magick',f,'-depth','8','rgba:-'],capture_output=True,check=True).stdout
    return np.frombuffer(raw,np.uint8).reshape(512,512,4).astype(float)/255
def save(a,f):
    subprocess.run(['magick','-size','512x512','-depth','8','rgba:-',f],input=(np.clip(a,0,1)*255+.5).astype(np.uint8).tobytes(),check=True)
def gblur(m,s):
    r=max(1,int(3*s)); k=np.exp(-(np.arange(-r,r+1)**2)/(2*s*s)); k/=k.sum()
    p=np.pad(m,((r,r),(0,0)),mode='edge'); m=np.apply_along_axis(lambda c:np.convolve(c,k,'valid'),0,p)
    p=np.pad(m,((0,0),(r,r)),mode='edge'); return np.apply_along_axis(lambda c:np.convolve(c,k,'valid'),1,p)
def dil(m,r):
    o=m.copy()
    for dy in range(-r,r+1):
        for dx in range(-r,r+1):
            if dx*dx+dy*dy<=r*r: o|=np.roll(np.roll(m,dy,0),dx,1)
    return o
def nblur(img,w,s):
    d=np.maximum(gblur(w,s),1e-5); return np.stack([gblur(img[...,i]*w,s)/d for i in range(3)],2)
a=load(src); rgb=a[...,:3]; al=a[...,3]; mn=rgb.min(2)
core=mn>0.80
# сглаженный край S: граница ядра сдвинута наружу на ~1.5 px (ядро по 0.8 чуть уже настоящей S)
A=np.clip((gblur(dil(core,1).astype(float),0.9)-0.5)*2.2+0.5,0,1)
# цвет S: по строкам — медиана ядра (вертикальный перелив без полосы плашки), сглаженная
Scol=np.zeros((512,3)); have=np.zeros(512,bool)
for y in range(512):
    m=core[y]
    if m.sum()>3: Scol[y]=np.median(rgb[y][m],0); have[y]=True
yy=np.arange(512)
for i in range(3): Scol[:,i]=np.interp(yy,yy[have],Scol[have,i])
k=np.ones(9)/9
for i in range(3): Scol[:,i]=np.convolve(np.pad(Scol[:,i],4,mode='edge'),k,'valid')
SC=np.repeat(Scol[:,None,:],512,1)
# фон
F=(mn>0.30)
bgw=(~dil(F,20)).astype(float)*(al>0.5)
bg=nblur(rgb,bgw,45)
# (1) исправленный X Swift: у концов S заменить пиксели плашки (не тень) — S по краю A, позади фон
ys,xs=np.nonzero(core); t=xs-ys; Y,X=np.mgrid[0:512,0:512]
zone=np.zeros((512,512),bool)
for kk in (np.argmax(t),np.argmin(t)):
    zone|=((Y-ys[kk])**2+(X-xs[kk])**2)<RAD**2
# ось плашки по её видимой средней части
cand=F&~dil(core,4)
mid=cand&~zone
py,px=np.nonzero(mid); P0=np.stack([px,py],1).astype(float); mu=P0.mean(0)
u,sv,vt=np.linalg.svd(P0-mu,full_matrices=False); d=vt[0]
perp=np.abs((X-mu[0])*(-d[1])+(Y-mu[1])*d[0])
wid=np.percentile(np.abs((P0-mu)@np.array([-d[1],d[0]])),97)
P=cand&zone&(perp<wid+5)&(mn>0.30)
P=dil(P,1)&~dil(core,1)&(perp<wid+6)
base=nblur(rgb,((mn<0.30)&~dil(core,3)&~dil(P,2)).astype(float),5)
w=np.clip(gblur(P.astype(float),0.7)*1.8,0,1)*(~core)
fix=a.copy(); fix[...,:3]=w[...,None]*base+(1-w[...,None])*rgb
print('axis',d,'wid',wid,'P',int(P.sum()))
save(fix,out+'-fixed.png')
W=np.clip(gblur(dil(F,22).astype(float),8)*1.6,0,1)[...,None]
clean=a.copy(); clean[...,:3]=W*bg+(1-W)*rgb; save(clean,out+'-bg.png')
save(np.dstack([SC,A]),out+'-S.png')
print('ok')
