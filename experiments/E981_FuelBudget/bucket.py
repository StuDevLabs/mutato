import sys,re,collections
c=collections.Counter(); big=[]
for l in sys.stdin:
    m=re.search(r'maxratio=(\d+)',l); f=re.search(r' fuel=([\d,]+)',l)
    if not m or not f: continue
    fu=int(f.group(1).replace(',','')); r=int(m.group(1)); dec=l.split()[2]
    b='a:<=2' if r<=2 else 'b:<=10' if r<=10 else 'c:<=100' if r<=100 else 'd:>100'
    c[b]+=1
    if r>10: big.append(l.strip()[:230])
print(sorted(c.items()))
print('\n'.join(big))
