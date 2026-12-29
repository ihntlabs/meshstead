import { escapeHtmlAttribute } from '@/features/chat/components/mcp-apps/csp'
import type { HostThemeMode } from '@/features/chat/components/mcp-apps/hostStyles'

export const MESHSTEAD_APP_CSP =
  "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; font-src data:; connect-src 'none'; base-uri 'none'; form-action 'none'; object-src 'none'"

export const MESHSTEAD_APP_CHANNEL = 'meshstead-app-v1'
export const APP_STATE_KEY_RE = /^[a-zA-Z0-9._:-]{1,64}$/
export const MAX_APP_STATE_VALUE_BYTES = 65_536
export const MAX_APP_DB_SQL_LENGTH = 16_384
export const MAX_APP_DB_PARAMS = 64
export const MAX_APP_FILE_BYTES = 15 * 1024 * 1024
export const MAX_APP_LIST_BATCH = 25
export const MAX_APP_LIST_TEXT_LENGTH = 500
export const MAX_APP_LIST_WRITES_PER_MIN = 30

const LEADING_DOCTYPE_RE = /^\uFEFF?\s*(?:<!doctype\s+html(?:\s+[^>]*)?>)?/i
const CSS_VAR_NAME_RE = /^--[a-zA-Z0-9-]+$/
const CSS_VAR_VALUE_RE = /^[^{};<>]+$/

export interface AppSdkUser {
  personId: string
  displayName: string
  role: string
}

export interface AppSrcdocInit {
  appId: string
  theme: HostThemeMode
  styleVars: Record<string, string>
  user: AppSdkUser
  initialState: Record<string, unknown>
  maxFileBytes?: number
  canWriteData?: boolean
  canManage?: boolean
}

export function safeJsonForScript(value: unknown): string {
  return JSON.stringify(value)
    .replaceAll('<', '\\u003c')
    .replaceAll('>', '\\u003e')
    .replaceAll('&', '\\u0026')
    .replaceAll('\u2028', '\\u2028')
    .replaceAll('\u2029', '\\u2029')
}

export function buildHostVarsCss(styleVars: Record<string, string>, theme: HostThemeMode): string {
  const declarations: string[] = [`color-scheme:${theme}`]
  for (const [key, value] of Object.entries(styleVars)) {
    const cleanVal = value.trim()
    if (!CSS_VAR_NAME_RE.test(key) || !cleanVal || !CSS_VAR_VALUE_RE.test(cleanVal)) continue
    declarations.push(`${key}:${cleanVal}`)
  }
  return `:root{${declarations.join(';')}}`
}

function buildSdkBootstrapScript(init: AppSrcdocInit): string {
  const payload = safeJsonForScript({
    channel: MESHSTEAD_APP_CHANNEL,
    appId: init.appId,
    theme: init.theme,
    user: init.user,
    initialState: init.initialState,
    maxFileBytes: init.maxFileBytes ?? MAX_APP_FILE_BYTES,
    canWriteData: init.canWriteData !== false,
    canManage: Boolean(init.canManage),
  })

  return `(function(){
var cfg=${payload};
var listeners=[];
var pending=new Map();
var seq=0;
var currentTheme=cfg.theme==='dark'?'dark':'light';
var localState=Object.assign({},cfg.initialState||{});
document.documentElement.dataset.colorMode=currentTheme;
document.documentElement.classList.toggle('dark',currentTheme==='dark');
function applyVars(vars){
if(!vars||typeof vars!=='object')return;
var root=document.documentElement.style;
var keys=Object.keys(vars);
for(var i=0;i<keys.length;i++){
var k=keys[i];
if(k.indexOf('--')===0&&typeof vars[k]==='string')root.setProperty(k,vars[k]);
}
}
function sendRequest(action,body){
return new Promise(function(resolve,reject){
var id='r'+(++seq);
var timer=setTimeout(function(){
pending.delete(id);
reject(new Error('App request timed out.'));
},15000);
pending.set(id,{resolve:resolve,reject:reject,timer:timer});
parent.postMessage({channel:cfg.channel,type:'request',id:id,action:action,payload:body||{}},'*');
});
}
function readBlobAsBase64(blob){
return new Promise(function(resolve,reject){
if(blob.size<=0){reject(new Error('File cannot be empty.'));return;}
if(blob.size>cfg.maxFileBytes){reject(new Error('File exceeds '+cfg.maxFileBytes+' bytes.'));return;}
var reader=new FileReader();
reader.onload=function(){
var res=String(reader.result||'');
var comma=res.indexOf(',');
resolve(comma>=0?res.slice(comma+1):res);
};
reader.onerror=function(){reject(new Error('Could not read file.'));};
reader.readAsDataURL(blob);
});
}
window.addEventListener('message',function(ev){
if(ev.source!==parent)return;
var data=ev.data;
if(!data||data.channel!==cfg.channel)return;
if(data.type==='response'&&data.id&&pending.has(data.id)){
var entry=pending.get(data.id);
pending.delete(data.id);
clearTimeout(entry.timer);
if(data.ok)entry.resolve(data.result);
else entry.reject(new Error(data.error||'Request failed.'));
return;
}
if(data.type==='theme-change'){
currentTheme=data.theme==='dark'?'dark':'light';
document.documentElement.dataset.colorMode=currentTheme;
document.documentElement.classList.toggle('dark',currentTheme==='dark');
if(data.styleVars)applyVars(data.styleVars);
for(var i=0;i<listeners.length;i++){
try{listeners[i](currentTheme);}catch(_err){}
}
return;
}
if(data.type==='state-sync'&&data.entries&&typeof data.entries==='object'){
localState=Object.assign({},data.entries);
}
});
window.meshstead=Object.freeze({
appId:cfg.appId,
canWriteData:cfg.canWriteData!==false,
canManage:!!cfg.canManage,
get theme(){return currentTheme;},
onThemeChange:function(cb){
if(typeof cb!=='function')return function(){};
listeners.push(cb);
return function(){
var idx=listeners.indexOf(cb);
if(idx!==-1)listeners.splice(idx,1);
};
},
user:Object.freeze({
personId:cfg.user.personId,
displayName:cfg.user.displayName,
role:cfg.user.role
}),
storage:Object.freeze({
get:function(key){
return sendRequest('storage.get',{key:String(key)}).then(function(val){
if(val===undefined)delete localState[String(key)];
else localState[String(key)]=val;
return val;
});
},
set:function(key,value){
var k=String(key);
return sendRequest('storage.set',{key:k,value:value}).then(function(){
localState[k]=value;
});
},
delete:function(key){
var k=String(key);
return sendRequest('storage.delete',{key:k}).then(function(){
delete localState[k];
});
},
list:function(){
return sendRequest('storage.list',{}).then(function(entries){
localState=Object.assign({},entries||{});
return Object.assign({},localState);
});
}
}),
db:Object.freeze({
query:function(sql,params){
return sendRequest('db.query',{sql:String(sql||''),params:Array.isArray(params)?params:[]});
},
exec:function(sql,params){
return sendRequest('db.exec',{sql:String(sql||''),params:Array.isArray(params)?params:[]});
}
}),
files:Object.freeze({
list:function(){
return sendRequest('files.list',{});
},
upload:function(fileOrObj){
if(typeof Blob!=='undefined'&&fileOrObj instanceof Blob){
return readBlobAsBase64(fileOrObj).then(function(dataBase64){
return sendRequest('files.upload',{
fileName:typeof fileOrObj.name==='string'&&fileOrObj.name?fileOrObj.name:'file',
contentType:fileOrObj.type||undefined,
dataBase64:dataBase64
});
});
}
if(fileOrObj&&typeof fileOrObj==='object'&&typeof fileOrObj.dataBase64==='string'){
return sendRequest('files.upload',{
fileName:String(fileOrObj.fileName||'file'),
contentType:fileOrObj.contentType?String(fileOrObj.contentType):undefined,
dataBase64:fileOrObj.dataBase64
});
}
return Promise.reject(new Error('Pass a File, Blob, or { fileName, dataBase64 } object.'));
},
getDataUrl:function(fileId){
return sendRequest('files.getDataUrl',{fileId:String(fileId||'')});
},
delete:function(fileId){
return sendRequest('files.delete',{fileId:String(fileId||'')});
}
}),
lists:Object.freeze({
list:function(){
return sendRequest('lists.list',{});
},
addItem:function(listId,text){
return sendRequest('lists.addItem',{listId:String(listId||''),text:String(text||'')});
},
addItems:function(listId,texts){
return sendRequest('lists.addItems',{listId:String(listId||''),texts:Array.isArray(texts)?texts.map(String):[]});
}
}),
toast:function(message,kind){
parent.postMessage({channel:cfg.channel,type:'notify',action:'toast',payload:{message:String(message||''),kind:typeof kind==='string'?kind:'info'}},'*');
},
openChat:function(prompt){
parent.postMessage({channel:cfg.channel,type:'notify',action:'openChat',payload:{prompt:String(prompt||'')}},'*');
}
});
})();`
}

/**
 * Prepends the offline CSP meta tag at character 0 before any app bytes, followed by
 * live Meshstead theme CSS variables and the `window.meshstead` SDK shim.
 */
export function buildAppSrcdoc(html: string, init: AppSrcdocInit): string {
  const cspTag = `<!doctype html><meta http-equiv="Content-Security-Policy" content="${escapeHtmlAttribute(MESHSTEAD_APP_CSP)}">`
  const styleTag = `<style data-meshstead-host-vars>${buildHostVarsCss(init.styleVars, init.theme)}</style>`
  const sdkTag = `<script data-meshstead-sdk>${buildSdkBootstrapScript(init)}</script>`
  const body = html.replace(LEADING_DOCTYPE_RE, '')
  return `${cspTag}${styleTag}${sdkTag}${body}`
}
