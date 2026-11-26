import json,os,sys,time,uuid,urllib.request,urllib.error,statistics as st
from concurrent.futures import ThreadPoolExecutor
cfg=json.load(open(os.path.expanduser('~/.hindsight/coding-agent.json'))); B=cfg['apiUrl']; T=cfg['apiToken']
run=uuid.uuid4().hex[:10]; P='meshstead-spike-'+run+'-'; mine=set(); L=[]
def log(*a):
    s=' '.join(str(x) for x in a); print(s,flush=True); L.append(s)
def call(m,p,body=None,timeout=180):
    if '/banks/' in p:
        bank=p.split('/banks/')[1].split('/')[0].split('?')[0]
        assert bank in mine, 'refusing bank not mine: '+bank
    r=urllib.request.Request(B+p,method=m,data=json.dumps(body).encode() if body is not None else None,headers={'Authorization':'Bearer '+T,'Content-Type':'application/json'})
    t=time.time()
    try:
        with urllib.request.urlopen(r,timeout=timeout) as x: raw=x.read(); return x.status,(json.loads(raw) if raw else None),time.time()-t
    except urllib.error.HTTPError as e:
        raw=e.read().decode(errors='replace')[:300]; return e.code,raw,time.time()-t
    except Exception as e: return -1,type(e).__name__+': '+str(e)[:120],time.time()-t
def banks():
    s,j,_=call('GET','/v1/default/banks'); return {b['bank_id'] for b in j['banks']}
def mk(n):
    b=P+n; mine.add(b); assert b not in banks(); s,j,t=call('PUT','/v1/default/banks/'+b,{'name':b}); log('create',n,s,round(t,2)); return b
U=lambda b,x:'/v1/default/banks/'+b+x
def retain(b,doc,text,asyn=False,op=None,ts='2026-11-20T12:00:00Z'):
    body={'items':[{'content':text,'document_id':doc,'timestamp':ts,'update_mode':'replace','context':'a private chat'}],'async':asyn}
    if op: body['operation_id']=op
    return call('POST',U(b,'/memories'),body)
def recall(b,q,budget='low',types=None,mt=1500):
    body={'query':q,'budget':budget,'max_tokens':mt,'prefer_observations':True,'include':{'entities':None}}
    if types: body['types']=types
    return call('POST',U(b,'/memories/recall'),body,60)
def has(j,*ws): s=json.dumps(j).lower(); return [w for w in ws if w.lower() in s]
def listed(b,**q):
    s,j,_=call('GET',U(b,'/memories/list?limit=200'+''.join(f'&{k}={v}' for k,v in q.items()))); return j
def settle(b,limit=300):
    t=time.time()
    while time.time()-t<limit:
        s,j,_=call('GET',U(b,'/stats?refresh=true'))
        if isinstance(j,dict) and j.get('pending_operations')==0 and j.get('pending_consolidation')==0: return round(time.time()-t,1),j
        time.sleep(3)
    return 'TIMEOUT',j
def opwait(b,op,limit=180):
    t=time.time()
    while time.time()-t<limit:
        s,j,_=call('GET',U(b,'/operations/'+op))
        if isinstance(j,dict) and j.get('status') in('completed','failed','cancelled'): return j['status'],round(time.time()-t,1)
        time.sleep(1)
    return 'TIMEOUT',limit
try:
    Z=mk('z')
    subj=['fence','gutter','tax form','car battery','library card','piano tuning','garden shed','passport photo','tent pole','oven seal','bike chain','printer ink','water meter','curtain rail','cat flap','wood stain','phone bill','door hinge','rain barrel','lamp shade']
    fill=[f'I sorted out the {s} on day {d} and it took about {d+1} hours.' for d in range(2) for s in subj]
    tgt=[('t1','I cannot eat walnuts, I ended up in hospital once.','What should someone know before cooking for me?','walnut'),('t2','Pella plays violin every Wednesday at five.','Where does my daughter need to be midweek?','violin'),
         ('t3','Flying makes me panic so we take the train.','Should we book plane tickets for the trip?','train'),('t4','My mother lives in Ravensgate and turns eighty in June.','Any family birthdays coming up?','eighty'),
         ('t5','I only drink decaf after my heart scare.','What coffee should I order for them?','decaf'),('t6','The spare key is under the copper heron.','I am locked out, how do I get in?','heron'),
         ('t7','We call the green van Gertrude.','Who is Gertrude?','van'),('t8','I do best with short answers and no lists.','How should you reply to me?','short')]
    for i in range(0,len(fill),20): call('POST',U(Z,'/memories'),{'items':[{'content':x,'document_id':f'f{i+n}','timestamp':'2026-11-01T09:00:00Z'} for n,x in enumerate(fill[i:i+20])],'async':False},300)
    for d,x,_,_ in tgt: retain(Z,d,x)
    log('settle',settle(Z,600)[0])
    for d,x,q,w in tgt:
        for types in (None,['world','experience']):
            s,j,t=recall(Z,q,'low',types); res=j.get('results',[]); doc=[n for n,o in enumerate(res,1) if o.get('document_id')==d or w in o['text'].lower()]
            log('Q',repr(q[:45]),'types',types,'rank by document or word',doc[:1],'of',len(res)); 
            if types is None: [log('     top',o.get('type'),o['text'][:110]) for o in res[:3]]
    obs=listed(Z,type='observation').get('items',[]); non=[o['text'] for o in obs if any(c in o['text'].lower() for c in (' el ',' la ',' que ',' los ',' und ',' der ',' le ','ñ','ó','é','的'))]
    log('observations',len(obs),'not English (rough):',len(non),[x[:90] for x in non[:4]])
    for d,x,q,w in tgt: log('target',d,'observations from it:',[o['text'][:100] for o in obs if w in o['text'].lower() or any(m['document_id']==d for m in listed(Z,document_id=d).get('items',[]) if m['id'] in (o.get('source_memory_ids') or []))][:2])
    s,j,_=call('GET',U(Z,'/llm-requests?limit=200&status=error')); it=(j or {}).get('items',[]) if isinstance(j,dict) else []
    log('error rows',len(it)); 
    if it:
        log('keys',sorted(it[0].keys()))
        from collections import Counter
        log(Counter((str(r.get('operation')),str(r.get('scope')),str(r.get('provider')),str(r.get('model'))) for r in it).most_common(4)); log(Counter(str(r.get('error') or r.get('error_message') or r.get('error_type'))[:200] for r in it).most_common(4))
    s,j,_=call('GET',U(Z,'/llm-requests?limit=200&status=success')); it=(j or {}).get('items',[]) if isinstance(j,dict) else []
    log(Counter((str(r.get('operation')),str(r.get('scope')),str(r.get('provider')),str(r.get('model'))) for r in it).most_common(6) if it else 'no success rows')
finally:
    for b in sorted(mine):
        for _ in range(3):
            s,_,_=call('DELETE','/v1/default/banks/'+b)
            if s in (200,204,404): break
            time.sleep(2)
    left=[b for b in banks() if b.startswith(P)]
    log('CLEANUP left:',left); open(os.path.join(os.path.dirname(__file__),'result3.txt'),'w').write('\n'.join(L))
