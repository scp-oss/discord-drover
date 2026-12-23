import math
def squircle(n=5, r=256, c=256):
    pts=[]
    for i in range(360):
        t=2*math.pi*i/360; ct,st=math.cos(t),math.sin(t)
        pts.append(f"{c+r*math.copysign(abs(ct)**(2/n),ct):.1f} {c+r*math.copysign(abs(st)**(2/n),st):.1f}")
    return "M"+" L".join(pts)+" Z"
SQ=squircle()
# S как у X Swift: плоские верх/низ, скругления, толстый штрих с круглыми концами
S="M356 150 C334 132 300 126 262 126 C206 126 178 150 178 186 C178 226 214 240 262 252 C318 266 352 280 352 322 C352 362 318 386 258 386 C214 386 184 376 162 358"
# D — полупрозрачный «штрих» под S (как диагональ в логотипе X Swift)
D="M110 112 V400 H246 C360 400 418 336 418 256 C418 176 360 112 246 112 Z"
def svg(sw_s, sw_d, sm=False):
    return f'''<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512" width="512" height="512">
<defs>
  <filter id="b60" x="-50%" y="-50%" width="200%" height="200%"><feGaussianBlur stdDeviation="60"/></filter>
  <filter id="b3"><feGaussianBlur stdDeviation="3"/></filter>
  <filter id="sh" x="-20%" y="-20%" width="140%" height="140%"><feDropShadow dx="-6" dy="10" stdDeviation="9" flood-color="#0a1838" flood-opacity=".75"/></filter>
  <linearGradient id="glass" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fffdfb"/><stop offset=".55" stop-color="#f6f2fb"/><stop offset="1" stop-color="#d6e2f6"/></linearGradient>
  <linearGradient id="ghost" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#d3dcef" stop-opacity=".8"/><stop offset="1" stop-color="#a9b9da" stop-opacity=".62"/></linearGradient>
  <radialGradient id="vig" cx="50%" cy="50%" r="70%"><stop offset=".6" stop-color="#050d24" stop-opacity="0"/><stop offset="1" stop-color="#050d24" stop-opacity=".55"/></radialGradient>
  <clipPath id="c"><path d="{SQ}"/></clipPath>
</defs>
<g clip-path="url(#c)">
  <rect width="512" height="512" fill="#183564"/>
  <g filter="url(#b60)">
    <circle cx="70" cy="70" r="150" fill="#3554c4" opacity=".9"/>
    <circle cx="470" cy="60" r="120" fill="#2f5fc0" opacity=".7"/>
    <circle cx="460" cy="460" r="150" fill="#3a78c4" opacity=".75"/>
    <circle cx="40" cy="430" r="120" fill="#2b4fb0" opacity=".7"/>
    <circle cx="256" cy="256" r="150" fill="#14305c" opacity=".9"/>
  </g>
  <rect width="512" height="512" fill="url(#vig)"/>
  <path d="{D}" fill="none" stroke="url(#ghost)" stroke-width="{sw_d}" stroke-linejoin="round" filter="url(#sh)"/>
  <g filter="url(#sh)">
    <path d="{S}" fill="none" stroke="#7d93c4" stroke-width="{sw_s}" stroke-linecap="round" stroke-linejoin="round" transform="translate(-5,7)"/>
    <path d="{S}" fill="none" stroke="url(#glass)" stroke-width="{sw_s}" stroke-linecap="round" stroke-linejoin="round"/>
  </g>
  {"" if sm else f'<path d="M340 142 C318 136 292 136 262 136 C222 136 200 150 192 170" fill="none" stroke="#fff" stroke-opacity=".7" stroke-width="10" stroke-linecap="round" filter="url(#b3)"/>'}
  <path d="{SQ}" fill="none" stroke="#fff" stroke-opacity=".12" stroke-width="4"/>
</g>
</svg>'''
open("ds2.svg","w").write(svg(66,50)); open("ds2-sm.svg","w").write(svg(80,60,True)); print("ok")
