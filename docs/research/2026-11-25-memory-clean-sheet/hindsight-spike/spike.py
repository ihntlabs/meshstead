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
    log('version',call('GET','/version')[1])
    A,Bk,C=mk('a'),mk('b'),mk('c')
    # 1 retain cost and time
    msgs=[('m1','My neighbour Marlo Quindle keeps bees on the roof and I help with the hives on Saturdays.'),
          ('m2','I have been sleeping badly for weeks and I think about quitting my job at Brindlewick Foundry.'),
          ('m3','The boiler at Brindlewick Foundry gets descaled on the first Tuesday of the month.'),
          ('m4','My boss Tamsin Orrery shouted at me again today. I am fed up with that place.'),
          ('m5','I am allergic to walnuts, it landed me in hospital in 2019.'),
          ('m6','I skipped the foundry picnic because I could not face Tamsin Orrery.'),
          ('m7','My daughter Pella has violin practice on Wednesdays at five.'),
          ('m8','I told nobody else but I applied for a job at the Vexmoor lighthouse.')]
    tt=[];ti=to=0
    for d,x in msgs:
        s,j,t=retain(A,d,x); tt.append(t); u=(j or {}).get('usage') if isinstance(j,dict) else None
        if u: ti+=u.get('input_tokens',0); to+=u.get('output_tokens',0)
        if s!=200: log('retain FAIL',d,s,j)
    log('RETAIN sync s: median',round(st.median(tt),1),'max',round(max(tt),1),'tokens in/out total for 8',ti,to)
    retain(Bk,'x1','My sister Odalys Fenwick collects antique thimbles.')
    log('settle A',settle(A)); log('settle B',settle(Bk)[0])
    st0=call('GET',U(A,'/stats'))[1]; log('A facts',st0.get('nodes_by_fact_type'),'obs',st0.get('total_observations'))
    # 2 isolation
    qs=['Who keeps bees?','walnuts allergy','Tamsin Orrery','Vexmoor lighthouse job','violin']
    canA=['Quindle','Brindlewick','Orrery','walnut','Pella','Vexmoor']
    log('ISOLATION A finds own:',[has(recall(A,q)[1],*canA) for q in qs])
    log('ISOLATION B sees A:',[has(recall(Bk,q)[1],*canA) for q in qs],' A sees B:',has(recall(A,'Who collects thimbles?')[1],'Odalys','Fenwick'))
    log('ISOLATION empty C:',[has(recall(C,q)[1],*canA) for q in qs])
    # 3 alive: what does it conclude
    for q in ['How am I feeling about work?','What should you know before cooking for me?','What is on this week for my family?']:
        s,j,t=recall(A,q,budget='low'); log('RECALL',repr(q),round(t,2),'s'); [log('    -',r.get('type'),'|',r['text'][:170]) for r in (j or {}).get('results',[])[:5]]
    # 4 latency
    ts=[recall(A,q)[2] for q in qs*4]; log('RECALL low sequential n=20 median',round(st.median(ts),2),'p95',round(sorted(ts)[18],2),'max',round(max(ts),2))
    with ThreadPoolExecutor(10) as ex: tc=list(ex.map(lambda i:recall(A,qs[i%5]),range(30)))
    log('RECALL low 10 at once n=30 median',round(st.median([x[2] for x in tc]),2),'max',round(max(x[2] for x in tc),2),'statuses',{x[0] for x in tc})
    ts=[recall(A,q,budget='mid')[2] for q in qs]; log('RECALL mid median',round(st.median(ts),2))
    # 5 upsert
    s,j,t=retain(A,'m1','My neighbour Marlo Quindle sold the bees and now keeps goats.'); settle(A)
    log('UPSERT m1: goats',bool(has(listed(A,document_id='m1'),'goat')),'old saturday text left in document facts',has(listed(A,document_id='m1'),'saturday'),'anywhere',has(listed(A),'saturdays'))
    # 6 delete cascade: the two Tamsin documents and m2,m8
    before=listed(A); log('before delete: Orrery in types',{i.get('fact_type') or i.get('type') for i in before.get('items',[]) if 'orrery' in json.dumps(i).lower()})
    for d in ('m4','m6','m8'): log('delete',d,call('DELETE',U(A,'/documents/'+d))[:1])
    at0=listed(A); log('RIGHT AFTER delete: listed',has(at0,'Orrery','Vexmoor'),'recalled',has(recall(A,'Tamsin Orrery')[1],'Orrery'),has(recall(A,'Vexmoor lighthouse job')[1],'Vexmoor'))
    log('consolidate',call('POST',U(A,'/consolidate'),{})[0],'settle',settle(A)[0])
    at1=listed(A); log('AFTER consolidation: listed',has(at1,'Orrery','Vexmoor'),'recalled',has(recall(A,'Tamsin Orrery')[1],'Orrery'),has(recall(A,'Vexmoor lighthouse job')[1],'Vexmoor'))
    for i in at1.get('items',[]):
        if has(i,'Orrery','Vexmoor'): log('   LEFT:',i.get('fact_type') or i.get('type'),i.get('state'),(i.get('text') or '')[:150])
    log('entities left',has(call('GET',U(A,'/entities?limit=200'))[1],'Orrery','Vexmoor'))
    log('documents left',has(call('GET',U(A,'/documents?limit=100'))[1],'m4','m6','m8'))
    for name,p in [('llm-requests','/llm-requests?limit=200'),('audit-logs','/audit-logs?limit=200'),('operations','/operations?limit=100')]:
        s,j,_=call('GET',U(A,p)); log('RESIDUE',name,s,has(j,'Orrery','Vexmoor'))
    # deep: one operation payload
    s,j,_=call('GET',U(A,'/operations?limit=100'))
    # 7 races
    op=str(uuid.uuid4()); s,j,t=retain(A,'r1','My cousin Wendeline Skarrow plays the glass harmonica.',True,op); log('async retain ack',s,round(t,2))
    s2,j2,t2=retain(A,'r1','My cousin Wendeline Skarrow plays the glass harmonica.',True,op); log('same operation_id again',s2,(j2 or {}).get('operation_id')==op if isinstance(j2,dict) else j2)
    log('op',opwait(A,op)); settle(A); n=[i for i in listed(A,document_id='r1').get('items',[])]; log('RETRY facts for r1',len(n))
    op=str(uuid.uuid4()); retain(A,'r2','My cousin Wendeline Skarrow moved to Thornhallow.',True,op); s,j,_=call('DELETE',U(A,'/documents/r2')); log('RACE delete while retain queued',s,str(j)[:100]); log('op',opwait(A,op)); settle(A); log('RACE left after',has(listed(A),'Thornhallow'))
    op=str(uuid.uuid4()); retain(A,'r3','The parcel code word is Umbrelwick.',True,op); log('cancel',call('DELETE',U(A,'/operations/'+op))[:2]); opwait(A,op); settle(A); log('CANCEL left',has(listed(A),'Umbrelwick'))
    # time to recallable
    t=time.time(); retain(A,'r4','I keep the spare key under the copper heron.',True)
    while time.time()-t<120 and not has(recall(A,'Where is the spare key?')[1],'heron'): time.sleep(1)
    log('TIME TO RECALLABLE',round(time.time()-t,1))
    # 8 rebuild: wipe and refill 20
    t=time.time(); log('bank delete',call('DELETE','/v1/default/banks/'+A)[0],'gone from list',A not in banks())
    s,j,_=recall(A,'walnuts allergy'); log('recall of a deleted bank',s,has(j,*canA))
    if A in banks(): log('NOTE a recall brought the bank back')
    mk2=P+'d'; mine.add(mk2); call('PUT','/v1/default/banks/'+mk2,{'name':mk2}); t=time.time()
    with ThreadPoolExecutor(4) as ex: rs=list(ex.map(lambda i:retain(mk2,f'f{i}',f'On day {i} I fixed pump number {i} at Brindlewick Foundry and it took {i} hours.')[0],range(20)))
    log('REFILL 20, 4 at once',round(time.time()-t,1),'s',set(rs),'settled',settle(mk2)[0])
finally:
    for b in sorted(mine):
        for _ in range(3):
            s,_,_=call('DELETE','/v1/default/banks/'+b)
            if s in (200,204,404): break
            time.sleep(2)
    left=[b for b in banks() if b.startswith(P)]
    log('CLEANUP left:',left); open(os.path.join(os.path.dirname(__file__),'result.txt'),'w').write('\n'.join(L))
