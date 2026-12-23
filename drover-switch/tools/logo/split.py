# ds3.svg -> ds3-<layer>.svg: только один слой (остальные группы удалены), прозрачный фон
import re
s=open('ds3.svg').read()
L=['bg','D','plank','S']
def grp(name):
    i=s.index(f'<g id="{name}"'); d=0; j=i
    for m in re.finditer(r'<g\b|</g>', s[i:]):
        d += 1 if m.group()=='<g' or m.group().startswith('<g') else -1
        if d==0: j=i+m.end(); break
    return i,j
for keep in L+['rim']:
    t=s
    for name in L:
        if name==keep: continue
        i,j=(lambda a: a)(grp(name)) if t is s else (None,None)
    # пересчёт на копии
    t=s
    for name in sorted([n for n in L if n!=keep], key=lambda n: -grp(n)[0]):
        i,j=grp(name); t=t[:i]+t[j:]
    if keep!='rim': t=t.replace('<path d="'+t.split('<path d="')[-1].split('"')[0]+'" fill="none" stroke="#fff" stroke-opacity=".12"', '<path d="M0 0" fill="none" stroke="#fff" stroke-opacity="0"')
    open(f'L-{keep}.svg','w').write(t)
print('ok')
