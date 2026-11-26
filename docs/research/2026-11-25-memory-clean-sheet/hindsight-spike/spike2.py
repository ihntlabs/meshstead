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
    A,Z=mk('a'),mk('z')
    # (a) conclusions that merge several sources
    M=[('k1','The dog next door, Biscuit, barked past midnight again.'),('k2','Biscuit the dog next door barked until two. I barely slept.'),
       ('k3','Third night in a row Biscuit kept me up. The owner, Hollis Peverwink, says the dog is anxious.'),('k4','Biscuit was quiet last night, finally.'),
       ('k5','Biscuit the dog barked again and I missed my morning swim at the Larkmere baths.'),('k6','I usually swim at the Larkmere baths before work.')]
    for n,(d,x) in enumerate(M): retain(A,d,x,ts=f'2026-11-{10+n}T08:00:00Z')
    call('POST',U(A,'/consolidate'),{}); log('settle',settle(A)[0])
    obs=listed(A,type='observation').get('items',[])
    if obs: log('observation keys',sorted(obs[0].keys()))
    for o in obs: log('  OBS',len(o.get('source_memory_ids') or o.get('source_fact_ids') or []),'|',o['text'][:200])
    merged=[o for o in obs if len(o.get('source_memory_ids') or o.get('source_fact_ids') or [])>1]
    log('MERGED observations:',len(merged))
    call('DELETE',U(A,'/documents/k3')); log('after deleting k3 (the owner Hollis Peverwink): listed',has(listed(A),'Peverwink','anxious'),'recalled',has(recall(A,'Who owns the dog Biscuit?')[1],'Peverwink'))
    call('POST',U(A,'/consolidate'),{}); log('settle',settle(A)[0])
    for o in listed(A,type='observation').get('items',[]): log('  OBS after',len(o.get('source_memory_ids') or o.get('source_fact_ids') or []),'|',o['text'][:200])
    log('after consolidation: listed',has(listed(A),'Peverwink','anxious'),'recalled',has(recall(A,'Who owns the dog Biscuit?')[1],'Peverwink'),'entities',has(call('GET',U(A,'/entities?limit=200'))[1],'Peverwink'))
    # (b) races
    import threading
    for k,dl in (('s1',0.4),('s2',1.5)):
        th=threading.Thread(target=lambda:retain(A,k,f'The {k} marker is Glimmerfax{k}.')); th.start(); time.sleep(dl); r=call('DELETE',U(A,'/documents/'+k))[0]; th.join(); settle(A)
        log('SYNC retain, delete during at',dl,'s: delete',r,'left',has(listed(A),'Glimmerfax'+k)); call('DELETE',U(A,'/documents/'+k)); settle(A); log('   second delete after it returned: left',has(listed(A),'Glimmerfax'+k))
    op=str(uuid.uuid4()); retain(A,'q1','The code word is Vintersky.',True,op); time.sleep(.3); call('DELETE',U(A,'/operations/'+op)); w=opwait(A,op); settle(A); log('CANCEL async after .3s status',w,'left',has(listed(A),'Vintersky')); call('DELETE',U(A,'/documents/q1')); settle(A); log('   delete after: left',has(listed(A),'Vintersky'))
    # (c) finding the right thing among many
    subj=['fence','gutter','tax form','car battery','library card','piano tuning','garden shed','passport photo','tent pole','oven seal','bike chain','printer ink','water meter','curtain rail','cat flap','wood stain','phone bill','door hinge','rain barrel','lamp shade']
    fill=[f'I sorted out the {s} on day {d} and it took about {d+1} hours.' for d in range(4) for s in subj]
    tgt=[('t1','I cannot eat walnuts, I ended up in hospital once.','What should someone know before cooking for me?','walnut'),('t2','Pella plays violin every Wednesday at five.','Where does my daughter need to be midweek?','violin'),
         ('t3','Flying makes me panic so we take the train.','Should we book plane tickets for the trip?','train'),('t4','My mother lives in Ravensgate and turns eighty in June.','Any family birthdays coming up?','eighty'),
         ('t5','I only drink decaf after my heart scare.','What coffee should I order for them?','decaf'),('t6','The spare key is under the copper heron.','I am locked out, how do I get in?','heron'),
         ('t7','We call the green van Gertrude.','Who is Gertrude?','van'),('t8','I do best with short answers and no lists.','How should you reply to me?','short')]
    for i in range(0,len(fill),20): call('POST',U(Z,'/memories'),{'items':[{'content':x,'document_id':f'f{i+n}','timestamp':'2026-11-01T09:00:00Z'} for n,x in enumerate(fill[i:i+20])],'async':False},300)
    for d,x,_,_ in tgt: retain(Z,d,x)
    log('settle',settle(Z,600)[0]); ss=call('GET',U(Z,'/stats?refresh=true'))[1]; log('Z facts',ss.get('nodes_by_fact_type'),'links',ss.get('total_links'))
    for bud in ('low','mid'):
        ranks=[]
        for d,x,q,w in tgt:
            s,j,t=recall(Z,q,bud); r=[n for n,o in enumerate(j.get('results',[]),1) if w in o['text'].lower()]; ranks.append(r[0] if r else None); n=len(j.get('results',[]))
        log('FIND',bud,'rank of the right memory per question',ranks,'results returned',n)
    ts=[recall(Z,q)[2] for _,_,q,_ in tgt*3]; log('RECALL bigger bank median',round(st.median(ts),2),'max',round(max(ts),2))
    with ThreadPoolExecutor(4) as ex: tc=list(ex.map(lambda i:recall(Z,tgt[i%8][2])[2],range(16)))
    log('RECALL 4 at once median',round(st.median(tc),2),'max',round(max(tc),2))
    # (d) cost and residue
    for b,n in ((A,'A'),(Z,'Z')):
        s,j,_=call('GET',U(b,'/llm-requests/stats')); log('LLM stats',n,s,json.dumps(j)[:900])
    s,j,_=call('GET',U(A,'/llm-requests?limit=200')); log('TRACE rows A',len((j or {}).get('items',[])) if isinstance(j,dict) else j,'hold deleted',has(j,'Peverwink'))
    call('DELETE','/v1/default/banks/'+A); s,j,_=call('GET',U(A,'/llm-requests?limit=200')); log('TRACE after bank delete',s,has(j,'Peverwink'),str(j)[:120]); log('did reading bring the bank back',A in banks())
finally:
    for b in sorted(mine):
        for _ in range(3):
            s,_,_=call('DELETE','/v1/default/banks/'+b)
            if s in (200,204,404): break
            time.sleep(2)
    left=[b for b in banks() if b.startswith(P)]
    log('CLEANUP left:',left); open(os.path.join(os.path.dirname(__file__),'result2.txt'),'w').write('\n'.join(L))
