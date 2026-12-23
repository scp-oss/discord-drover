import math, sys
def squircle(n=5, r=256, c=256):
    pts=[]
    for i in range(360):
        t=2*math.pi*i/360; ct,st=math.cos(t),math.sin(t)
        x=c+r*math.copysign(abs(ct)**(2/n),ct); y=c+r*math.copysign(abs(st)**(2/n),st)
        pts.append(f"{x:.1f} {y:.1f}")
    return "M"+" L".join(pts)+" Z"
SQ=squircle()
D="M104 144 H140 C208 144 226 204 226 256 C226 308 208 368 140 368 H104 Z"
S="M414 170 C398 146 370 134 340 134 C302 134 278 154 278 190 C278 230 314 242 348 254 C388 268 420 282 420 322 C420 360 390 378 350 378 C316 378 290 366 274 344"
def svg(sw, sm=False):
    hl = "" if sm else f'''
  <g transform="translate(-6,0)" fill="none" stroke="#fff" stroke-opacity=".55" stroke-linecap="round" stroke-linejoin="round" stroke-width="{sw*0.18:.0f}" filter="url(#blur)">
    <path d="M110 150 H140 C190 150 210 180 216 214"/><path d="M402 160 C386 146 366 140 340 140 C312 140 292 152 286 176"/>
  </g>'''
    return f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512" width="512" height="512">
<defs>
  <linearGradient id="bg" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#2b2f8f"/><stop offset=".5" stop-color="#1b1f5c"/><stop offset="1" stop-color="#262c86"/></linearGradient>
  <radialGradient id="g1" cx="18%" cy="12%" r="55%"><stop offset="0" stop-color="#6d78ff" stop-opacity=".55"/><stop offset="1" stop-color="#6d78ff" stop-opacity="0"/></radialGradient>
  <radialGradient id="g2" cx="88%" cy="90%" r="50%"><stop offset="0" stop-color="#5865f2" stop-opacity=".6"/><stop offset="1" stop-color="#5865f2" stop-opacity="0"/></radialGradient>
  <radialGradient id="g3" cx="50%" cy="50%" r="45%"><stop offset="0" stop-color="#0b0e33" stop-opacity=".45"/><stop offset="1" stop-color="#0b0e33" stop-opacity="0"/></radialGradient>
  <linearGradient id="glass" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fffefc"/><stop offset=".55" stop-color="#f4f1ff"/><stop offset="1" stop-color="#d9dcff"/></linearGradient>
  <filter id="drop" x="-20%" y="-20%" width="140%" height="140%"><feDropShadow dx="0" dy="10" stdDeviation="12" flood-color="#070a2b" flood-opacity=".7"/></filter>
  <filter id="blur"><feGaussianBlur stdDeviation="2.5"/></filter>
  <clipPath id="c"><path d="{SQ}"/></clipPath>
</defs>
<g clip-path="url(#c)">
  <rect width="512" height="512" fill="url(#bg)"/>
  <rect width="512" height="512" fill="url(#g1)"/>
  <rect width="512" height="512" fill="url(#g2)"/>
  <rect width="512" height="512" fill="url(#g3)"/>
  <g transform="translate(-6,0)" fill="none" stroke-linecap="round" stroke-linejoin="round" filter="url(#drop)">
    <path d="{D}" stroke="#a9b0ff" stroke-opacity=".5" stroke-width="{sw}" transform="translate(6,8)"/>
    <path d="{S}" stroke="#a9b0ff" stroke-opacity=".5" stroke-width="{sw}" transform="translate(6,8)"/>
    <path d="{D}" stroke="url(#glass)" stroke-width="{sw}"/>
    <path d="{S}" stroke="url(#glass)" stroke-width="{sw}"/>
  </g>{hl}
  <path d="{SQ}" fill="none" stroke="#fff" stroke-opacity=".14" stroke-width="4"/>
</g>
</svg>'''
open("ds.svg","w").write(svg(46)); open("ds-sm.svg","w").write(svg(62, True))
print("ok")
