# DS-логотип слоями (SVG-группы = слои в Illustrator/Inkscape): bg, D, plank, S.
# S — векторная обводка буквы из логотипа X Swift (tools/logo/blue.png, trace.py), плашка укорочена (концы спрятаны под S).
import sys
exec(open('gen2.py').read().split('def svg(')[0])          # squircle(), SQ, D
S=open(sys.argv[1]).read().strip()
def svg(sm=False):
    dw=60 if sm else 50
    return f'''<svg xmlns="http://www.w3.org/2000/svg" xmlns:inkscape="http://www.inkscape.org/namespaces/inkscape" viewBox="0 0 512 512" width="512" height="512">
<defs>
  <filter id="b60" x="-50%" y="-50%" width="200%" height="200%"><feGaussianBlur stdDeviation="60"/></filter>
  <filter id="sh" x="-20%" y="-20%" width="140%" height="140%"><feDropShadow dx="-6" dy="10" stdDeviation="9" flood-color="#0a1838" flood-opacity=".75"/></filter>
  <linearGradient id="glass" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fffdfb"/><stop offset=".55" stop-color="#f4f1fb"/><stop offset="1" stop-color="#cfdcf0"/></linearGradient>
  <linearGradient id="ghost" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#d3dcef" stop-opacity=".8"/><stop offset="1" stop-color="#a9b9da" stop-opacity=".62"/></linearGradient>
  <radialGradient id="vig" cx="50%" cy="50%" r="70%"><stop offset=".6" stop-color="#050d24" stop-opacity="0"/><stop offset="1" stop-color="#050d24" stop-opacity=".55"/></radialGradient>
  <clipPath id="c"><path d="{SQ}"/></clipPath>
</defs>
<g clip-path="url(#c)">
 <g id="bg" inkscape:groupmode="layer" inkscape:label="bg">
  <rect width="512" height="512" fill="#183564"/>
  <g filter="url(#b60)">
   <circle cx="70" cy="70" r="150" fill="#3554c4" opacity=".9"/>
   <circle cx="470" cy="60" r="120" fill="#2f5fc0" opacity=".7"/>
   <circle cx="460" cy="460" r="150" fill="#3a78c4" opacity=".75"/>
   <circle cx="40" cy="430" r="120" fill="#2b4fb0" opacity=".7"/>
   <circle cx="256" cy="256" r="150" fill="#14305c" opacity=".9"/>
  </g>
  <rect width="512" height="512" fill="url(#vig)"/>
 </g>
 <g id="D" inkscape:groupmode="layer" inkscape:label="D">
  <path d="{D}" fill="none" stroke="url(#ghost)" stroke-width="{dw}" stroke-linejoin="round" filter="url(#sh)"/>
 </g>
 <g id="plank" inkscape:groupmode="layer" inkscape:label="plank">
  <path d="M362 146 L150 362" stroke="#c4d2e6" stroke-opacity=".62" stroke-width="{56 if sm else 46}" stroke-linecap="round"/>
 </g>
 <g id="S" inkscape:groupmode="layer" inkscape:label="S">
  <path d="{S}" fill="url(#glass)" filter="url(#sh)"/>
 </g>
 <path d="{SQ}" fill="none" stroke="#fff" stroke-opacity=".12" stroke-width="4"/>
</g></svg>'''
open('ds3.svg','w').write(svg()); open('ds3-sm.svg','w').write(svg(True)); print('ok')
