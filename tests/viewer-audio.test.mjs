// The Mac sound jitter buffer, driven by simulated packet arrivals. No audio device is opened.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
import * as core from '../src/Windows/viewer-core.mjs';
import {JitterBuffer} from '../src/Windows/viewer-audio.mjs';

const RATE=48000,PACKET=960,QUANTUM=128;
const tone=(i,hz)=>Math.round(8000*Math.sin(i*2*Math.PI*hz/RATE));
function packet(k){const pcm=new Int16Array(PACKET*2);for(let i=0;i<PACKET;i++){pcm[2*i]=tone(k*PACKET+i,440);pcm[2*i+1]=tone(k*PACKET+i,660);}return pcm;}
// The Mac captures 20 ms packets back to back. transit(k, captured) is how many seconds after its
// capture packet k reaches the buffer; packets keep their order, as they do on one connection.
// macClock stretches the Mac's 20 ms against this PC's clock. deviceStall(t) is true while the
// sound device takes nothing. delayMs is how old the sound being played is, sampled per quantum.
function listen({seconds,transit=()=>.005,macClock=1,deviceStall=()=>false,until=Infinity}){
  const buffer=new JitterBuffer(RATE),delays=[],output=[],left=new Float32Array(QUANTUM),right=new Float32Array(QUANTUM);
  let next=0,nextAt=0,lastArrival=0,maxStep=0,previous=0,exact=0,inexact=0;
  const arrival=k=>{const captured=(k+1)*PACKET*macClock/RATE;return Math.max(lastArrival,captured+transit(k,captured));};
  nextAt=arrival(0);
  for(let frame=0;frame<seconds*RATE;frame+=QUANTUM){
    const now=frame/RATE;
    while(nextAt<=now&&next*PACKET/RATE<until){buffer.push(packet(next));lastArrival=nextAt;next++;nextAt=arrival(next);}
    if(deviceStall(now))continue;
    const from=buffer.read,steady=buffer.playing&&buffer.speed===1&&buffer.frac===0&&buffer.spliceLeft===0&&buffer.fadeIn===0;
    buffer.pull(left,right);
    for(let i=0;i<QUANTUM;i++){maxStep=Math.max(maxStep,Math.abs(left[i]-previous));previous=left[i];}
    if(steady&&buffer.playing&&buffer.read===from+QUANTUM){for(let i=0;i<QUANTUM;i++){if(left[i]===Math.fround(tone(from+i,440)/32768)&&right[i]===Math.fround(tone(from+i,660)/32768))exact++;else inexact++;}}
    output.push(left.some(v=>v!==0));
    delays.push({at:now,playing:buffer.playing,ms:(frame-buffer.read*macClock)/RATE*1000});
  }
  const during=(from,to=Infinity)=>delays.filter(d=>d.playing&&d.at>=from&&d.at<to).map(d=>d.ms);
  return {buffer,delays,output,maxStep,exact,inexact,worst:(from,to)=>Math.max(...during(from,to)),best:(from,to)=>Math.min(...during(from,to))};
}
{
  const run=listen({seconds:20});
  assert.equal(run.buffer.underruns,0);assert.equal(run.buffer.drops,0,'a steady stream is never cut');
  assert.ok(run.worst(4)<=60,`steady sound stays close to the picture, got ${run.worst(4).toFixed(1)} ms`);
  assert.ok(run.best(4)>=25,'a 20 ms packet that took 5 ms to arrive cannot be played sooner than that');
  const last=listen({seconds:20}),tail=last.delays.filter(d=>d.at>=15);
  assert.ok(tail.every(d=>d.playing));assert.equal(last.buffer.speed,1,'a settled stream plays at its own speed');
  assert.ok(last.exact>RATE*5&&last.inexact===0,'at its own speed the buffer hands on the Mac samples unchanged');
  console.log('PASS steady Mac sound is played unchanged and within 60 ms of its capture');
}
{
  // The fault: packets held up for 180 ms, then delivered together. The earlier scheduler played
  // the burst after the audio already queued, and sound stayed that far behind from then on.
  const stall=t=>t>=5&&t<5.18;
  const run=listen({seconds:60,transit:(k,captured)=>stall(captured)?5.18-captured+.005:.005});
  assert.equal(run.buffer.underruns,1,'a stall longer than the buffer is heard once');
  assert.ok(run.worst(6.5,25)<=105,`sound is back near the picture within a second and a half, got ${run.worst(6.5,25).toFixed(1)} ms`);
  assert.ok(run.worst(40)<=60,`the allowance for a stall expires, got ${run.worst(40).toFixed(1)} ms`);
  assert.ok(run.maxStep<.06,`cuts and restarts are faded, largest step ${run.maxStep.toFixed(3)}`);
  console.log('PASS after a 180 ms stall the sound returns to the picture instead of staying behind');
}
{
  // A link that hiccups for 35 ms every two seconds should be covered, not heard every time.
  const run=listen({seconds:60,transit:(k,captured)=>{const phase=captured%2;return phase>=1&&phase<1.035?1.035-phase+.005:.005;}});
  assert.ok(run.buffer.underruns<=2,`recurring jitter is learned, heard ${run.buffer.underruns} times`);
  const early=listen({seconds:12,transit:(k,captured)=>{const phase=captured%2;return phase>=1&&phase<1.035?1.035-phase+.005:.005;}});
  assert.equal(run.buffer.underruns,early.buffer.underruns,'no hiccup is heard after the first twelve seconds');
  assert.ok(run.worst(12)<=95,`covering 35 ms of jitter costs about that much delay, got ${run.worst(12).toFixed(1)} ms`);
  console.log('PASS recurring 35 ms jitter is absorbed without growing the delay beyond it');
}
for(const macClock of [1-300e-6,1+300e-6]){
  // The Mac and this PC count 48 kHz with different crystals; five minutes at 300 ppm is 90 ms.
  const run=listen({seconds:300,macClock});
  assert.equal(run.buffer.underruns,0);assert.equal(run.buffer.drops,0,'clock drift is followed by speed alone');
  assert.ok(run.worst(4)<=62&&run.best(4)>=25,`drift does not build up, got ${run.best(4).toFixed(1)}-${run.worst(4).toFixed(1)} ms`);
  assert.ok(run.maxStep<.06);
  console.log(`PASS a Mac clock ${macClock<1?'faster':'slower'} than this PC's is followed without cuts or gaps`);
}
{
  // Sound starting with a burst (the first packets arrive together) must not start late.
  const run=listen({seconds:5,transit:(k,captured)=>captured<.2?.2-captured:.005});
  assert.ok(run.worst(1.5)<=60,`a starting burst is trimmed, got ${run.worst(1.5).toFixed(1)} ms`);
  console.log('PASS a burst at the start does not start the sound late');
}
for(const hiccup of [.08,.25]){
  // The sound device (or the audio thread) stops taking audio while packets keep arriving.
  const run=listen({seconds:12,deviceStall:t=>t>=5&&t<5+hiccup});
  assert.ok(run.worst(6.5)<=62,`audio piled up during a ${hiccup*1000} ms device hiccup is dropped, got ${run.worst(6.5).toFixed(1)} ms`);
  assert.ok(run.maxStep<.06,`the cut is cross-faded, largest step ${run.maxStep.toFixed(3)}`);
  console.log(`PASS a ${hiccup*1000} ms sound device hiccup does not leave the sound behind`);
}
{
  // The stream pauses for three seconds (no packets at all): not a reason to hold more audio.
  const run=listen({seconds:14,transit:(k,captured)=>captured>=5&&captured<8?8-captured+.005:.005});
  assert.equal(run.buffer.underruns,0,'a paused stream is not counted as late audio');
  assert.ok(run.worst(8.5)<=60,`sound restarts near the picture after a pause, got ${run.worst(8.5).toFixed(1)} ms`);
  console.log('PASS a paused stream restarts without extra delay');
}
{
  const run=listen({seconds:2,until:PACKET/RATE});
  const first=run.output.indexOf(true);
  assert.ok(first>=0&&first*QUANTUM/RATE<.2,'a single short sound is still played, within a fifth of a second');
  assert.equal(run.buffer.playing,false);
  console.log('PASS a lone packet is played rather than held for more audio');
}
{
  const buffer=new JitterBuffer(RATE),left=new Float32Array(QUANTUM),right=new Float32Array(QUANTUM);
  buffer.push(new Int16Array(0));buffer.push(new Int16Array(1));
  assert.equal(buffer.write,0,'empty and half-frame packets add nothing');
  buffer.push(new Int16Array(RATE*4).fill(1000));
  assert.ok(buffer.write-buffer.read<=RATE/2,'an oversized packet cannot wrap the ring over itself');
  for(let i=0;i<2000;i++)buffer.pull(left,right);
  assert.ok(left.every(v=>v===0)&&!buffer.playing,'silence follows when nothing more arrives');
  const stats=buffer.stats();
  for(const key of ['bufferMs','targetMs','gapMs','droppedMs','underruns','drops','packets','speed'])assert.ok(Number.isFinite(stats[key])&&stats[key]>=0,key+' is a plain number for the diagnostic log');
  console.log('PASS malformed packets are bounded and statistics stay numeric');
}

// The viewer hands packets to the worklet without touching them on the UI thread.
const source=fs.readFileSync('src/Windows/viewer.mjs','utf8').replace(/^import[^\n]+\n/,'');
function viewer({worklet}){
  const state={posted:[],scheduled:[],modules:[],messages:[],resumed:0,clock:0};let handler,stats;
  const noop=()=>{};
  class Node{constructor(context,name,options){state.node={name,options};this.port={postMessage:(data,transfer)=>state.posted.push({data,transfer}),set onmessage(h){state.report=h;}};}connect(){state.connected=true;}}
  class Context{
    constructor(options){state.options=options;this.destination={};this.state='suspended';this.baseLatency=.01;this.outputLatency=.03;
      if(worklet!=='missing')this.audioWorklet={addModule:url=>{state.modules.push(url);return worklet==='fails'?Promise.reject(Error('blocked')):Promise.resolve();}};}
    get currentTime(){return state.clock;}
    resume(){state.resumed++;this.state='running';return Promise.resolve();}
    createBuffer(channels,frames,rate){return {duration:frames/rate,getChannelData:()=>new Float32Array(frames)};}
    createBufferSource(){const s={connect:noop,start:at=>state.scheduled.push(at)};return s;}
  }
  const canvas={width:640,height:480,style:{},focus:noop,addEventListener:noop,getBoundingClientRect:()=>({left:0,top:0,width:640,height:480}),getContext:()=>({clearRect:noop,drawImage:noop})};
  const sandbox={...core,console,AudioContext:Context,AudioWorkletNode:Node,performance:{now:()=>state.clock*1000},Uint8Array,Int16Array,DataView,Map,Blob,Number,Math,Promise,ArrayBuffer,atob:s=>Buffer.from(s,'base64').toString('binary'),setInterval:fn=>{stats=fn;},setTimeout:noop,clearTimeout:noop,requestAnimationFrame:noop,cancelAnimationFrame:noop,window:{addEventListener:noop},document:{querySelector:s=>s==='canvas'?canvas:{textContent:''},body:{classList:{toggle:noop}}},chrome:{webview:{postMessage:m=>state.messages.push(m),addEventListener:(type,h)=>{handler=h;}}}};
  vm.runInContext(source,vm.createContext(sandbox));
  return {state,send:m=>handler({data:m}),stats:()=>{stats();return state.messages.filter(m=>m.type==='stats').at(-1);}};
}
const pcm=Buffer.from(packet(3).buffer).toString('base64');
{
  const v=viewer({worklet:'ok'});
  v.send({type:'audio',pcm,age:21000});await Promise.resolve();await Promise.resolve();
  assert.deepEqual(v.state.modules,['viewer-audio.mjs']);assert.equal(v.state.options.sampleRate,48000);
  assert.equal(v.state.node.name,'mac-lan-audio');assert.deepEqual([...v.state.node.options.outputChannelCount],[2]);assert.ok(v.state.connected);
  assert.equal(v.state.resumed,1,'a suspended sound device is asked to start');
  assert.equal(v.state.posted.length,0,'audio that arrives before the worklet has loaded is not queued up behind it');
  v.send({type:'audio',pcm,age:21000});
  assert.equal(v.state.posted.length,1);const sent=v.state.posted[0];
  assert.ok(sent.transfer[0]===sent.data,'the packet moves to the audio thread instead of being copied');
  assert.deepEqual([...new Int16Array(sent.data).subarray(0,8)],[...packet(3).subarray(0,8)],'PCM reaches the worklet byte for byte');
  assert.equal(v.state.scheduled.length,0,'nothing is scheduled from the UI thread while the worklet plays');
  v.state.report({data:{playing:true,bufferMs:24.5,targetMs:14,gapMs:22,speed:1,underruns:1,drops:2,droppedMs:60,packets:50}});
  const stats=v.stats();
  assert.equal(stats.audioMode,1);assert.equal(stats.audioBufferMs,24.5);assert.equal(stats.audioCaptureMs,21);assert.equal(stats.audioOutputMs,40);
  assert.equal(stats.audioUnderruns,1);assert.equal(stats.audioDrops,2);assert.equal(stats.audioDroppedMs,60);assert.equal(stats.audioGapMs,22);assert.equal(stats.audioTargetMs,14);
  assert.match(stats.message,/sound 86 ms/,'the status line adds capture, buffer and output delay');
  for(const bad of [{type:'audio',pcm:''},{type:'audio',pcm:5},{type:'audio',pcm:'A'.repeat(262145)}])v.send(bad);
  assert.equal(v.state.posted.length,1,'malformed audio messages are ignored');
  v.send({type:'audio',pcm,age:-5});v.send({type:'audio',pcm,age:9e9});v.send({type:'audio',pcm});
  assert.equal(v.stats().audioCaptureMs,21,'an implausible capture age is not reported');
  console.log('PASS the viewer passes Mac sound straight to the audio worklet and reports its delay');
}
for(const worklet of ['fails','missing']){
  const v=viewer({worklet});
  v.send({type:'audio',pcm});await Promise.resolve();await Promise.resolve();await Promise.resolve();
  v.send({type:'audio',pcm});v.send({type:'audio',pcm});
  assert.equal(v.state.posted.length,0);assert.ok(v.state.scheduled.length>=2,'without a worklet, sound still plays through scheduled buffers');
  assert.equal(v.stats().audioMode,2);
  console.log(`PASS sound falls back to scheduled buffers when the worklet ${worklet==='fails'?'cannot load':'is unsupported'}`);
}
