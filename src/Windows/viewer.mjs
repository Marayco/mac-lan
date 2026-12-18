import {parseFrame,SequenceGate,mapPointer,videoFrameDuration} from './viewer-core.mjs';
const canvas=document.querySelector('canvas'),ctx=canvas.getContext('2d',{alpha:false,desynchronized:true}),hint=document.querySelector('#hint');
const post=m=>chrome.webview.postMessage(m);
let decoder,configuredCodec,config,sequence=new SequenceGate(),armed=false,drawn=0,encode=0,lastDecode=0,started=performance.now(),pending=new Map(),jpegBusy=false,serial=0,renderGeneration=0,streamEpoch=0,lastBatch=0;
let frameDuration=videoFrameDuration({fps:60}),activationPointer=null,controlRequested=false,heldPointerButtons=0;
let recoveries=0;
const MAX_BATCH_FRAMES=8,MAX_BATCH_BYTES=4*1024*1024,MAX_BUFFERED_FRAMES=64,MAX_BUFFERED_BYTES=8*1024*1024,MAX_BUFFERED_MS=250;
let encoded=[],bufferedBytes=0,pumping=false,queueTimer=null,picture=null,paintRequest=null,queuedJpeg=null;
const input=m=>post({...m,epoch:streamEpoch});
function show(text){hint.textContent=text;}
function reset(clearPicture=true){
  renderGeneration++;if(queueTimer!==null){clearTimeout(queueTimer);queueTimer=null;}if(paintRequest!==null){cancelAnimationFrame(paintRequest);paintRequest=null;}
  if(picture){picture.frame.close();picture=null;}if(decoder){try{decoder.close();}catch{}decoder=null;}
  configuredCodec=null;sequence.reset();pending.clear();encoded=[];bufferedBytes=0;queuedJpeg=null;clearMove();
  if(clearPicture){ctx.clearRect(0,0,canvas.width,canvas.height);drawn=0;}
}
// A reset viewer asks the Mac for a keyframe instead of waiting for the next periodic one.
// The Mac's current pointer shape (resize arrows, I-beam, hand) replaces the plain arrow.
// The page only allows blob: images, so the PNG becomes a blob URL; it is a 2x image.
let cursorUrl=null;
function setCursor(m){
  if(typeof m.png!=='string'||m.png.length>65536||!Number.isFinite(m.x)||!Number.isFinite(m.y))return;
  try{
    const url=URL.createObjectURL(new Blob([base64Bytes(m.png)],{type:'image/png'}));
    canvas.style.cursor=`-webkit-image-set(url("${url}") 2x) ${Math.max(0,Math.round(m.x))} ${Math.max(0,Math.round(m.y))}, default`;
    if(cursorUrl)URL.revokeObjectURL(cursorUrl);cursorUrl=url;
  }catch{}
}
// Mac audio: 16-bit stereo PCM at 48 kHz. Each packet goes straight to a jitter buffer on the
// audio thread (viewer-audio.mjs), which keeps the sound close to the picture and brings it
// back there after a stall. audioMode: 0 while that worklet loads, 1 playing through it,
// 2 when it cannot load and packets are scheduled back to back from this thread instead.
let audioContext=null,audioNode=null,audioMode=0,audioStats=null,audioCaptureMs=0,audioAt=0;
function startAudio(){
  const context=audioContext=new AudioContext({sampleRate:48000,latencyHint:'interactive'});
  const loading=context.audioWorklet?.addModule('viewer-audio.mjs');
  if(!loading){audioMode=2;return;}
  loading.then(()=>{
    const node=new AudioWorkletNode(context,'mac-lan-audio',{numberOfInputs:0,numberOfOutputs:1,outputChannelCount:[2]});
    node.port.onmessage=e=>{audioStats=e.data;};node.connect(context.destination);audioNode=node;audioMode=1;
  }).catch(()=>{audioMode=2;});
}
// age: microseconds between the Mac capturing the packet's first sample and sending it.
function playAudio(pcm,age){
  if(typeof pcm!=='string'||pcm.length===0||pcm.length>262144)return;
  try{
    if(!audioContext)startAudio();
    if(audioContext.state==='suspended')audioContext.resume?.().catch(()=>{});
    if(Number.isFinite(age)&&age>=0&&age<2000000)audioCaptureMs=age/1000;
    // Audio that arrives while the worklet loads is let go: queued, it would start the sound late.
    if(audioMode===0)return;
    const bytes=base64Bytes(pcm);
    if(audioMode===1){audioNode.port.postMessage(bytes.buffer,[bytes.buffer]);return;}
    const samples=new Int16Array(bytes.buffer,0,bytes.byteLength>>1);const frames=samples.length>>1;if(frames===0)return;
    const buffer=audioContext.createBuffer(2,frames,48000);const left=buffer.getChannelData(0),right=buffer.getChannelData(1);
    for(let i=0;i<frames;i++){left[i]=samples[2*i]/32768;right[i]=samples[2*i+1]/32768;}
    const source=audioContext.createBufferSource();source.buffer=buffer;source.connect(audioContext.destination);
    const now=audioContext.currentTime;if(audioAt<now+0.02||audioAt>now+0.25)audioAt=now+0.05;
    source.start(audioAt);audioAt+=buffer.duration;
  }catch{}
}
function recover(message){
  const code=message.startsWith('Decoder delayed')?'decoder-delayed':message.startsWith('Video sequence')?'sequence-gap':message.startsWith('Decoder reset')?'decoder-error':'frame-error';
  const health={queueFrames:encoded.length+pending.size,bufferedBytes,decoderQueue:decoder?.decodeQueueSize??0,recoveries:++recoveries};
  reset(false);show(message);post({type:'keyframe',epoch:streamEpoch,code,...health});
}
function epochFor(m,advance=false){
  if(m.epoch===undefined)return streamEpoch===0;
  if(!Number.isSafeInteger(m.epoch)||m.epoch<=0||m.epoch<streamEpoch)return false;
  if(m.epoch>streamEpoch){if(!advance)return false;reset();config=null;activationPointer=null;controlRequested=false;armed=false;document.body.classList.toggle('armed',false);streamEpoch=m.epoch;lastBatch=0;}
  return true;
}
function oldestBuffered(){return Math.min(pending.values().next().value?.queuedAt??Infinity,encoded[0]?.queuedAt??Infinity);}
function watchQueue(){
  if(queueTimer!==null){clearTimeout(queueTimer);queueTimer=null;}
  const oldest=oldestBuffered();if(!Number.isFinite(oldest))return;
  const generation=renderGeneration;
  queueTimer=setTimeout(()=>{if(generation!==renderGeneration)return;queueTimer=null;if(performance.now()-oldestBuffered()>=MAX_BUFFERED_MS)recover('Decoder delayed; waiting for a fresh keyframe');else watchQueue();},Math.max(1,MAX_BUFFERED_MS-(performance.now()-oldest)));
}
function present(frame,queuedAt){
  if(picture)picture.frame.close();picture={frame,queuedAt};if(paintRequest!==null)return;
  const generation=renderGeneration,epoch=streamEpoch;
  paintRequest=requestAnimationFrame(()=>{
    if(generation!==renderGeneration)return;paintRequest=null;const queued=picture;picture=null;if(!queued)return;const latest=queued.frame;
    try{
      if(performance.now()-queued.queuedAt>=MAX_BUFFERED_MS)return;
      const width=latest.displayWidth??latest.width,height=latest.displayHeight??latest.height;
      if(canvas.width!==width)canvas.width=width;if(canvas.height!==height)canvas.height=height;
      ctx.drawImage(latest,0,0);drawn++;post({type:'presented',epoch});
      show(armed?'CONTROLLING MAC - Ctrl+Alt+Shift+Backspace releases':'VIEW ONLY - click to control Mac');
    }finally{latest.close();}
  });
}
function pump(){
  if(pumping||!decoder||decoder.state!=='configured')return;
  if(performance.now()-oldestBuffered()>=MAX_BUFFERED_MS){recover('Decoder delayed; waiting for a fresh keyframe');return;}
  pumping=true;
  try{
    while(encoded.length&&decoder?.state==='configured'&&decoder.decodeQueueSize<2){
      const next=encoded.shift();pending.set(next.timestamp,next);
      decoder.decode(new EncodedVideoChunk({type:next.key?'key':'delta',timestamp:next.timestamp,data:next.data}));
    }
  }catch(err){recover('Decoder reset; waiting for keyframe: '+err.message);}
  finally{pumping=false;watchQueue();}
}
// atob plus a plain loop avoids a per-byte callback on every video frame.
function base64Bytes(text){const raw=atob(text),out=new Uint8Array(raw.length);for(let i=0;i<raw.length;i++)out[i]=raw.charCodeAt(i);return out;}
// Prefer GPU decode, but fall back to any available decoder after repeated
// failures with no decoded picture so PCs without usable hardware H.264 still show video.
let decoderAcceleration='prefer-hardware',decoderFailures=0;
function noteDecoderFailure(){if(++decoderFailures>=2&&decoderAcceleration!=='no-preference'){decoderAcceleration='no-preference';if(config)config={...config,hardwareAcceleration:decoderAcceleration};}}
function newDecoder(){
  const generation=renderGeneration;
  const created=new VideoDecoder({output:frame=>{
    if(generation!==renderGeneration||created!==decoder){frame.close();return;}
    const submitted=pending.get(frame.timestamp);if(!submitted){frame.close();return;}
    if(performance.now()-submitted.queuedAt>=MAX_BUFFERED_MS){frame.close();recover('Decoder delayed; waiting for a fresh keyframe');return;}
    pending.delete(frame.timestamp);bufferedBytes-=submitted.data.byteLength;lastDecode=performance.now()-submitted.queuedAt;
    decoderFailures=0;present(frame,submitted.queuedAt);pump();watchQueue();
  },error:e=>{if(generation===renderGeneration&&created===decoder){noteDecoderFailure();recover('Decoder reset; waiting for keyframe: '+e.message);}}});
  decoder=created;decoder.configure(config);configuredCodec=config.codec;
  decoder.addEventListener('dequeue',()=>{if(generation===renderGeneration&&created===decoder)pump();});
}
async function receivePacket(p,queuedAt=performance.now()){
  encode=p.encodeMs;
  if(p.kind===1){
    if(performance.now()-queuedAt>=MAX_BUFFERED_MS)return;
    if(jpegBusy){queuedJpeg={packet:p,queuedAt,generation:renderGeneration,epoch:streamEpoch};return;}jpegBusy=true;const generation=renderGeneration,epoch=streamEpoch;
    try{const image=await createImageBitmap(new Blob([p.data],{type:'image/jpeg'}));if(generation!==renderGeneration||epoch!==streamEpoch||performance.now()-queuedAt>=MAX_BUFFERED_MS){image.close();return;}lastDecode=performance.now()-queuedAt;present(image,queuedAt);}
    catch(err){if(generation===renderGeneration&&epoch===streamEpoch)recover('Video error: '+err.message);}
    finally{jpegBusy=false;const next=queuedJpeg;queuedJpeg=null;if(next&&next.generation===renderGeneration&&next.epoch===streamEpoch)void receivePacket(next.packet,next.queuedAt);}return;
  }
  if(p.key){const s=p.data;if(s.length>=8&&s[0]===0&&s[1]===0&&s[2]===0&&s[3]===1&&(s[4]&31)===7){const hex=n=>n.toString(16).padStart(2,'0');config={codec:'avc1.'+hex(s[5])+hex(s[6])+hex(s[7]),hardwareAcceleration:decoderAcceleration,optimizeForLatency:true};}}
  if(!config)return;
  // A decoder may fall behind briefly, but every delta still depends on the
  // earlier encoded pictures. Keep those references in order until dequeue.
  if(performance.now()-oldestBuffered()>=MAX_BUFFERED_MS||encoded.length+pending.size>=MAX_BUFFERED_FRAMES||bufferedBytes+p.data.byteLength>MAX_BUFFERED_BYTES){recover('Decoder delayed; waiting for a fresh keyframe');if(!p.key)return;}
  if(!sequence.accept(p.sequence,p.key)){recover('Video sequence changed; waiting for a fresh keyframe');return;}
  if(!decoder||decoder.state!=='configured'||configuredCodec!==config.codec){
    if(!p.key)return;if(decoder){reset(false);sequence.accept(p.sequence,true);}newDecoder();
  }
  const timestamp=Math.round(++serial*frameDuration);encoded.push({timestamp,key:p.key,data:p.data,queuedAt:performance.now()});bufferedBytes+=p.data.byteLength;pump();watchQueue();
}
chrome.webview.addEventListener('message',async e=>{
  const m=e.data;
  if(m.type==='armed'){if(!epochFor(m))return;const next=m.active===true;if(next&&!armed&&document.activeElement!==canvas)canvas.focus();armed=next;if(!next)heldPointerButtons=0;controlRequested=false;document.body.classList.toggle('armed',armed);show(armed?'CONTROLLING MAC � escape Ctrl+Alt+Shift+Backspace':'VIEW ONLY � control released');return;}
  if(m.type==='clear'){if(!epochFor(m,true))return;activationPointer=null;controlRequested=false;armed=false;heldPointerButtons=0;document.body.classList.toggle('armed',false);reset();config=null;show('VIEW ONLY - stream paused or disconnected');if(m.epoch!==undefined)post({type:'clearAck',epoch:streamEpoch});return;}
  if(m.type==='cursor'){setCursor(m);return;}
  if(m.type==='audio'){playAudio(m.pcm,m.age);return;}
  if(m.type==='video'){
    if(!epochFor(m,true))return;
    // Older desktop hosts advertise fill; always preserve the received picture's proportions.
    canvas.style.objectFit='contain';
    frameDuration=videoFrameDuration(m);
    if(m.codec==='jpeg'){if(config){reset();config=null;}return;}
    // Key packets carry SPS/PPS and configure themselves too; pipe delivery order is irrelevant.
    if(config?.codec===m.codec)return;
    if(jpegBusy||queuedJpeg)reset(false);config={codec:m.codec,hardwareAcceleration:decoderAcceleration,optimizeForLatency:true};
    return;
  }
  if(m.type!=='frame'&&m.type!=='frames')return;
  if(!epochFor(m))return;
  const batch=m.type==='frames';
  if(batch){if(!Number.isSafeInteger(m.batch)||m.batch<=lastBatch)return;lastBatch=m.batch;}
  const epoch=streamEpoch;let generation=renderGeneration;
  try{
    const values=batch?m.frames:[m.data];if(!Array.isArray(values)||values.length<1||values.length>MAX_BATCH_FRAMES)throw Error('Invalid frame batch');
    let bytes=0;const packets=values.map(value=>{if(typeof value!=='string'||value.length>Math.ceil(MAX_BATCH_BYTES/3)*4)throw Error('Invalid frame size');const b=base64Bytes(value);bytes+=b.byteLength;if(bytes>MAX_BATCH_BYTES)throw Error('Frame batch exceeds its byte limit');return parseFrame(b);});
    for(const p of packets){const operation=receivePacket(p);generation=renderGeneration;await operation;if(generation!==renderGeneration||epoch!==streamEpoch)break;}
  }catch(err){if(generation===renderGeneration&&epoch===streamEpoch)recover('Video error: '+err.message);}
  finally{post(batch?{type:'frameAck',epoch:m.epoch,batch:m.batch}:{type:'frameAck'});}
});
// Sound delay that can be measured here: Mac capture, the jitter buffer and this PC's sound
// output. The network adds its own share (about half the round trip shown beside it).
function audioHealth(){
  if(!audioContext)return {fields:{},text:''};
  const outputMs=Math.round(((audioContext.baseLatency||0)+(audioContext.outputLatency||0))*10000)/10;
  const fields={audioMode,audioCaptureMs,audioOutputMs:outputMs};
  if(audioMode!==1||!audioStats)return {fields,text:''};
  Object.assign(fields,{audioBufferMs:audioStats.bufferMs,audioTargetMs:audioStats.targetMs,audioGapMs:audioStats.gapMs,audioUnderruns:audioStats.underruns,audioDrops:audioStats.drops,audioDroppedMs:audioStats.droppedMs});
  return {fields,text:audioStats.playing?` · sound ${Math.round(audioCaptureMs+audioStats.bufferMs+outputMs)} ms`:''};
}
setInterval(()=>{let secs=(performance.now()-started)/1000;const sound=audioHealth();post({type:'stats',fps:drawn/Math.max(secs,.1),encodeMs:encode,decodeMs:lastDecode,queueFrames:encoded.length+pending.size,bufferedBytes,decoderQueue:decoder?.decodeQueueSize??0,recoveries,...sound.fields,message:`${(drawn/Math.max(secs,.1)).toFixed(1)} fps · encode ${encode.toFixed(1)} ms · local decode/submit ${lastDecode.toFixed(1)} ms · ${config?'H.264 (hardware preferred)':'JPEG'}${sound.text}`});drawn=0;started=performance.now();},1000);
function coords(e){const r=canvas.getBoundingClientRect();return mapPointer(e.clientX-r.left,e.clientY-r.top,r.width,r.height,canvas.width,canvas.height);}
// A high-polling mouse reports up to 1000 moves a second. Only the newest absolute
// position matters, so a burst collapses into one message per animation frame and any
// order-sensitive event (click, scroll, release) flushes the pending position first.
let pendingMove=null,moveFrame=0;
function clearMove(){pendingMove=null;if(moveFrame){cancelAnimationFrame(moveFrame);moveFrame=0;}}
function sendMove(){
  if(moveFrame){cancelAnimationFrame(moveFrame);moveFrame=0;}
  const p=pendingMove;pendingMove=null;
  if(p&&armed&&activationPointer===null)input({type:'move',...p});
}
function queueMove(p){
  pendingMove=p;
  if(!moveFrame)moveFrame=requestAnimationFrame(()=>{moveFrame=0;sendMove();});
}
canvas.addEventListener('pointermove',e=>{if(!armed||activationPointer!==null)return;const p=coords(e);if(p)queueMove(p);});
canvas.addEventListener('pointerdown',e=>{
  if(!Number.isInteger(e.button)||e.button<0||e.button>2){e.preventDefault();return;}
  const p=coords(e);if(!p){e.preventDefault();return;}if(activationPointer!==null||controlRequested)return;if(document.activeElement!==canvas)canvas.focus();
  if(!armed){if(e.button!==0)return;e.preventDefault();activationPointer=e.pointerId;canvas.setPointerCapture(e.pointerId);return;}
  e.preventDefault();canvas.setPointerCapture(e.pointerId);queueMove(p);sendMove();heldPointerButtons|=1<<e.button;input({type:'button',button:e.button,down:true});
});
canvas.addEventListener('pointerup',e=>{
  if(!Number.isInteger(e.button)||e.button<0||e.button>2){
    e.preventDefault();
    if(heldPointerButtons)releaseControl('pointer-cancel');
    if(canvas.hasPointerCapture(e.pointerId))canvas.releasePointerCapture(e.pointerId);
    return;
  }
  const activate=activationPointer===e.pointerId;
  if(activate){activationPointer=null;e.preventDefault();}
  else if(armed&&activationPointer===null&&canvas.hasPointerCapture(e.pointerId)){
    e.preventDefault();sendMove();heldPointerButtons&=~(1<<e.button);input({type:'button',button:e.button,down:false});
    // The final up may belong to a different button than the first down.
    // Revoke control if that chord left any forwarded press unreleased.
    if(heldPointerButtons)releaseControl('pointer-cancel');
  }
  if(canvas.hasPointerCapture(e.pointerId))canvas.releasePointerCapture(e.pointerId);
  // Commit the consumed click after capture is released. Native focus changes
  // during pointerdown can otherwise cancel that same activation gesture.
  if(activate&&coords(e)){controlRequested=true;input({type:'requestControl'});}
});
function releaseControl(reason){const notify=armed||activationPointer!==null||controlRequested;activationPointer=null;controlRequested=false;armed=false;heldPointerButtons=0;clearMove();if(notify)input({type:'blur',reason});}
canvas.addEventListener('pointercancel',e=>{if(activationPointer===e.pointerId||armed||controlRequested)releaseControl('pointer-cancel');if(canvas.hasPointerCapture(e.pointerId))canvas.releasePointerCapture(e.pointerId);});
canvas.addEventListener('lostpointercapture',e=>{if(activationPointer===e.pointerId)releaseControl('pointer-cancel');});
// A wheel notch arrives as 100. Sent whole it moved the Mac further than a Mac's own wheel
// does, so the distance is scaled down; the remainder carries over so fine scrolling still adds up.
const WHEEL_SCALE=.6;let wheelCarry=0;
canvas.addEventListener('wheel',e=>{if(armed&&activationPointer===null&&coords(e)){e.preventDefault();wheelCarry+=-(Number(e.deltaY)||0)*WHEEL_SCALE;const whole=Math.trunc(wheelCarry),delta=Math.max(-2400,Math.min(2400,whole));wheelCarry=whole===delta?wheelCarry-delta:0;if(delta){sendMove();input({type:'scroll',delta});}}},{passive:false});
canvas.addEventListener('contextmenu',e=>e.preventDefault());
// Dropping clips, songs, folders or .aep files straight onto the live Mac/After Effects view
// sends them directly to the Mac and imports them into the active After Effects project.
const dropOverlay=document.querySelector('#drop');
let dragDepth=0;
function hasFiles(e){const types=e.dataTransfer?.types;return !!types&&Array.from(types).includes('Files');}
function setDropOverlay(on){dropOverlay?.classList?.toggle('on',on);}
window.addEventListener('dragenter',e=>{if(!hasFiles(e))return;e.preventDefault();dragDepth++;setDropOverlay(true);if(e.dataTransfer)e.dataTransfer.dropEffect='copy';});
window.addEventListener('dragover',e=>{if(!hasFiles(e))return;e.preventDefault();setDropOverlay(true);if(e.dataTransfer)e.dataTransfer.dropEffect='copy';});
window.addEventListener('dragleave',e=>{if(dragDepth>0)dragDepth--;if(dragDepth===0)setDropOverlay(false);});
window.addEventListener('drop',e=>{
  dragDepth=0;setDropOverlay(false);
  if(!hasFiles(e))return;
  e.preventDefault();
  const files=e.dataTransfer?.files;
  if(files&&files.length>0&&typeof chrome.webview?.postMessageWithAdditionalObjects==='function'){
    chrome.webview.postMessageWithAdditionalObjects({type:'drop'},files);
  }
});
post({type:'loaded'});
window.addEventListener('blur',()=>{releaseControl('viewer-blur');dragDepth=0;setDropOverlay(false);});
