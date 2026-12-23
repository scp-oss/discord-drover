import numpy as np, subprocess, sys
f=sys.argv[1]; hw=float(sys.argv[2]); margin=3
raw=subprocess.run(['magick',f,'-depth','8','rgba:-'],capture_output=True,check=True).stdout
a=np.frombuffer(raw,np.uint8).reshape(512,512,4).astype(float)/255
core=a[...,:3].mean(2)>0.80
Y,X=np.mgrid[0:512,0:512]
def inside(cx,cy,r):
    m=((X-cx)**2+(Y-cy)**2)<=r*r
    return core[m].all()
best=None
for xs in range(120,220,2):
    for yt in range(100,180,2):
        if not inside(xs,yt,hw+margin): continue
        for yb in range(420,330,-2):
            if not inside(xs,yb,hw+margin): continue
            sc=(yb-yt)*2-(xs-110)
            if best is None or sc>best[0]: best=(sc,xs,yt,yb)
            break
print(best)
