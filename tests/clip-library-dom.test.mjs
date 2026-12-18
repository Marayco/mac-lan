// The clip library page in an isolated headless Chromium. Loopback content only;
// thumbnails point at a host that does not resolve, so they fail like a missing preview.
import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import path from 'node:path';
import http from 'node:http';
import {spawn} from 'node:child_process';

const candidates=[process.env.MACDOW_HEADLESS_BROWSER,
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
  'C:/Program Files/Microsoft/Edge/Application/msedge.exe',
  'C:/Program Files/Google/Chrome/Application/chrome.exe'].filter(Boolean);
let executable;for(const candidate of candidates){try{await fs.access(candidate);executable=candidate;break;}catch{}}
if(!executable)throw new Error('A Chromium browser is required for the headless DOM checks. Set MACDOW_HEADLESS_BROWSER to its executable.');
await fs.mkdir('.cache',{recursive:true});
const page=path.resolve('src/Windows/clip-library.html'),profile=await fs.mkdtemp(path.resolve('.cache/clip-dom-'));
const server=http.createServer(async(req,res)=>{
  if(req.url!=='/'){res.writeHead(404);res.end();return;}
  res.setHeader('Content-Type','text/html');res.end(await fs.readFile(page));
});
await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
const browser=spawn(executable,['--headless=new','--disable-gpu','--disable-extensions','--disable-background-mode','--disable-background-networking','--disable-component-update','--disable-sync','--no-first-run','--no-default-browser-check','--remote-debugging-port=0','--user-data-dir='+profile,'about:blank'],{windowsHide:true,stdio:'ignore'});
let socket,closing=false,closeBrowser;
const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms));
async function until(read,description){for(let i=0;i<150;i++){const value=await read();if(value)return value;await delay(20);}throw new Error('Timed out: '+description);}
try{
  const port=await until(async()=>{try{return(await fs.readFile(path.join(profile,'DevToolsActivePort'),'utf8')).split('\n')[0];}catch{return null;}},'headless browser startup');
  const pages=await(await fetch('http://127.0.0.1:'+port+'/json/list')).json();
  socket=new WebSocket(pages.find(p=>p.type==='page').webSocketDebuggerUrl);
  await new Promise((resolve,reject)=>{socket.onopen=resolve;socket.onerror=reject;});
  let id=0;const pending=new Map();
  socket.onmessage=e=>{const m=JSON.parse(e.data);if(!m.id)return;const call=pending.get(m.id);pending.delete(m.id);if(call)m.error?call.reject(new Error(m.error.message)):call.resolve(m.result);};
  socket.onclose=()=>{for(const call of pending.values())call.reject(new Error(closing?'Browser closed':'Headless browser disconnected'));pending.clear();};
  const send=(method,params={})=>new Promise((resolve,reject)=>{const number=++id;pending.set(number,{resolve,reject});socket.send(JSON.stringify({id:number,method,params}));});
  closeBrowser=()=>send('Browser.close').catch(()=>{});
  const evaluate=async expression=>{const result=await send('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true});if(result.exceptionDetails)throw new Error(result.exceptionDetails.text+': '+result.exceptionDetails.exception?.description);return result.result.value;};
  await send('Page.enable');
  await send('Page.addScriptToEvaluateOnNewDocument',{source:`
    window.messages=[];window.pwned=false;let callback;
    window.receive=m=>callback({data:m});
    chrome.webview={addEventListener:(_,handler)=>callback=handler,postMessage:message=>messages.push(message)};
  `});
  await send('Page.navigate',{url:'http://127.0.0.1:'+server.address().port+'/'});
  await until(()=>evaluate('window.messages?.some(m=>m.type==="ready")'),'clip library ready');

  const clip=(n,name,ext,copied,rel=name)=>({id:'c'+n,path:'/Users/u/Desktop/AE Projects/P/Footage/'+rel,rel,name,ext,bytes:1048576*n,modified:Date.parse('2026-12-01'),copied});
  await evaluate(`receive({type:'state',connected:true,macName:'Mac',scanning:false,busy:false,game:'csgo',games:['Black Ops II','csgo'],vlc:false,banner:null});
    receive({type:'library',version:1,game:'csgo',projects:[
      {name:'Montage',clips:${JSON.stringify([clip(1,'ace.mp4','mp4',false),clip(2,'old.mov','mov',true),clip(3,'b.webm','webm',false,'raw/b.webm')])}},
      {name:'<img src=x onerror="window.pwned=true">',clips:${JSON.stringify([clip(4,'<b onclick=x>clip</b>.mkv','mkv',false)])}}]})`);
  const rows=()=>evaluate('[...document.querySelectorAll(".clip")].map(r=>r.dataset.rel)');
  assert.deepEqual(await rows(),['ace.mp4','raw/b.webm','<b onclick=x>clip</b>.mkv'],'clips already in the chosen game are hidden');
  assert.equal(await evaluate('document.querySelectorAll(".thumb img[loading=lazy]").length'),3,'every clip has a lazily loaded frame thumbnail');
  assert.equal(await evaluate('window.pwned||document.querySelector(".project-name b, .clip-name b")!==null'),false,'project and clip names are shown as text, never markup');
  await evaluate('document.getElementById("showCopied").click()');
  assert.deepEqual(await rows(),['ace.mp4','old.mov','raw/b.webm','<b onclick=x>clip</b>.mkv'],'Show copied lists clips already in the game folder');
  assert.equal(await evaluate('document.querySelector(".clip.copied input.pick")'),null,'a copied clip cannot be selected again');
  await evaluate('document.querySelector(".project-head input.pick").click()');
  await evaluate('document.getElementById("btnCopy").click()');
  assert.deepEqual(await evaluate('messages.findLast(m=>m.type==="copy").paths.map(p=>p.split("/Footage/")[1])'),['ace.mp4','raw/b.webm'],'selecting a project selects only its clips not yet copied');
  assert.match(await evaluate('document.getElementById("btnCopy").textContent'),/^Copy 2 to csgo$/,'the copy button names how many clips go to which game');
  await evaluate('var f=document.getElementById("format");f.value="webm";f.dispatchEvent(new Event("change"))');
  assert.deepEqual(await rows(),['raw/b.webm'],'the format filter narrows the list');
  await evaluate('var f=document.getElementById("format");f.value="other";f.dispatchEvent(new Event("change"))');
  assert.deepEqual(await rows(),['<b onclick=x>clip</b>.mkv'],'Other lists formats besides MP4, MOV and WebM');
  await evaluate('var f=document.getElementById("format");f.value="";f.dispatchEvent(new Event("change"));var s=document.getElementById("search");s.value="ACE";s.dispatchEvent(new Event("input"))');
  assert.deepEqual(await rows(),['ace.mp4'],'search matches clip names regardless of case');
  await until(()=>evaluate('document.querySelector(".thumb.failed")!==null'),'thumbnail failure placeholder');
  assert.match(await evaluate('document.querySelector(".thumb .none").textContent'),/No preview/,'a clip without a frame shows a placeholder');

  await evaluate('var g=document.getElementById("game");g.value="Black Ops II";g.dispatchEvent(new Event("change"))');
  assert.equal(await evaluate('messages.findLast(m=>m.type==="game").game'),'Black Ops II','choosing a game asks for that game\'s copied state');
  await evaluate('var g=document.getElementById("game");g.value=[...g.options].at(-1).value;g.dispatchEvent(new Event("change"))');
  assert.equal(await evaluate('document.getElementById("newGame").classList.contains("show")'),true,'New game opens the folder name field');
  await evaluate('document.getElementById("newGameName").value="  Apex Legends ";document.getElementById("btnCreateGame").click()');
  assert.equal(await evaluate('messages.findLast(m=>m.type==="create-game").name'),'Apex Legends','creating a game folder sends the trimmed name');
  await evaluate('receive({type:"state",connected:true,macName:"Mac",scanning:false,busy:false,game:"",games:["csgo"],vlc:true,banner:{text:"Could not reach your Mac",kind:"err"}})');
  assert.equal(await evaluate('document.getElementById("btnCopy").disabled&&document.getElementById("btnCopy").textContent'),'Choose a game to copy','nothing can be copied before a game is chosen');
  assert.equal(await evaluate('document.getElementById("banner").className'),'banner show err','errors from the Mac are shown');
  await evaluate('document.getElementById("btnOpenGame").click()');
  assert.equal(await evaluate('messages.at(-1).type'),'reveal-game','Open Game Folder asks the Mac to show the folder');
  console.log('PASS clip library page: hides copied clips, Show copied, project selection, search and format filters, game choice and creation, escaped names');
}finally{
  closing=true;if(closeBrowser)void closeBrowser();
  for(let i=0;i<100&&browser.exitCode===null;i++)await delay(20);
  socket?.close();if(browser.exitCode===null)browser.kill();server.close();
}
