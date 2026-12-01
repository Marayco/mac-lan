// Mac sound on Windows. This file is the audio worklet and, for tests, an ordinary module.
//
// Packets of 20 ms arrive unevenly: Wi-Fi holds some back and delivers them together, and they
// cross two UI threads on the way here. JitterBuffer plays them at a steady rate while holding
// only as much audio as the recent arrival pattern needs, and returns to that after a stall.
// Sound that is held is sound behind the picture, so everything here works to hold little.
//
// It measures the low-water mark: the least audio left in the buffer during each half second.
// A steady stream keeps that mark at `safety`. Packets that came late show as dips in the mark,
// and the buffer holds enough extra to cover the deepest recent dip, up to `spreadCap`. A stall
// longer than that is heard as a short gap; afterwards the late audio is dropped rather than
// played behind the picture.
const SECONDS={safety:.012,initialSpread:.012,spreadCap:.05,window:.5,skipAt:.03,overflow:.1,startWait:.1,streamGap:.5,fade:.002,splice:.005,deadband:.003};
const HISTORY=40,RECENT=8; // windows: dips count for 20 s, the usual level is the median of 4 s
const hermite=(a,b,c,d,t)=>(((.5*(d-a)+1.5*(b-c))*t+a-2.5*b+2*c-.5*d)*t+.5*(c-a))*t+b;
export class JitterBuffer{
  constructor(sampleRate=48000){
    this.sampleRate=sampleRate;this.size=sampleRate; // a ring of one second
    for(const name in SECONDS)this[name]=Math.round(SECONDS[name]*sampleRate); // all in frames
    this.left=new Float32Array(this.size);this.right=new Float32Array(this.size);
    this.write=0;this.read=0;this.frac=0;this.speed=1; // absolute frame counts; frac is the position between two frames
    this.playing=false;this.waited=0;this.packet=0;this.clock=0;
    this.fadeIn=0;this.spliceFrom=0;this.spliceLeft=0;
    // Low-water marks are stored plus `removed`, the frames taken out since by drops and speed,
    // so that an old mark still says what it would be at the present amount of held audio.
    this.lows=[];this.low=Infinity;this.windowLeft=this.window;this.removed=0;
    this.target=this.safety+this.initialSpread;
    this.emptyAt=-1;
    this.underruns=0;this.drops=0;this.dropped=0;this.packets=0;this.lastPush=-1;this.maxGap=0;this.fillSum=0;this.pulls=0;
  }
  // 16-bit interleaved stereo.
  push(samples){
    let frames=samples.length>>1,from=0;if(frames===0)return;
    const most=this.size>>1;if(frames>most){from=(frames-most)*2;frames=most;}
    const size=this.size,left=this.left,right=this.right;
    for(let i=0,at=this.write%size;i<frames;i++,from+=2){left[at]=samples[from]/32768;right[at]=samples[from+1]/32768;if(++at===size)at=0;}
    this.write+=frames;this.packet=frames;this.packets++;
    if(this.lastPush>=0&&this.clock-this.lastPush>this.maxGap)this.maxGap=this.clock-this.lastPush;
    this.lastPush=this.clock;
    if(!this.playing){
      if(this.emptyAt>=0){this.resume(this.clock-this.emptyAt);this.emptyAt=-1;}
      if(this.write-this.read>most)this.read=this.write-most;
      return;
    }
    // Far more than late packets explain (the sound device stopped taking audio): go on from the newest.
    const keep=this.target+frames,held=this.write-this.read;
    if(held>keep+this.overflow)this.drop(held-keep,false);
  }
  // Fill one block for the sound device.
  pull(outLeft,outRight){
    const n=outLeft.length;
    if(!this.playing&&!this.begin(n)){outLeft.fill(0);outRight.fill(0);this.clock+=n;return;}
    // Back at its own speed the buffer returns to whole frames, where samples pass through unchanged.
    let gliding=this.speed===1&&this.frac!==0,speed=gliding?1.002:this.speed;
    const held=this.write-this.read;
    if(held<Math.ceil(n*speed)+3+this.fade){this.stop(outLeft,outRight,held);this.clock+=n;return;}
    const size=this.size,left=this.left,right=this.right,fade=this.fade,splice=this.splice;
    let read=this.read,frac=this.frac,fadeIn=this.fadeIn,spliceLeft=this.spliceLeft,spliceFrom=this.spliceFrom;
    for(let i=0;i<n;i++){
      const at=read%size;let l,r;
      if(frac===0){l=left[at];r=right[at];}
      else{
        const before=(at+size-1)%size,next=(at+1)%size,after=(at+2)%size;
        l=hermite(left[before],left[at],left[next],left[after],frac);r=hermite(right[before],right[at],right[next],right[after],frac);
      }
      if(spliceLeft>0){const old=spliceFrom%size,g=spliceLeft/splice;l=left[old]*g+l*(1-g);r=right[old]*g+r*(1-g);spliceFrom++;spliceLeft--;}
      if(fadeIn>0){const g=1-fadeIn/fade;l*=g;r*=g;fadeIn--;}
      outLeft[i]=l;outRight[i]=r;
      if(speed===1&&frac===0)read++;
      else{
        frac+=speed;const whole=Math.floor(frac);read+=whole;frac-=whole;
        if(gliding&&whole>1){frac=0;speed=1;gliding=false;}
      }
    }
    this.removed+=read-this.read-n;
    this.read=read;this.frac=frac;this.fadeIn=fadeIn;this.spliceLeft=spliceLeft;this.spliceFrom=spliceFrom;
    const left0=this.write-read;if(left0<this.low)this.low=left0;
    this.fillSum+=left0;this.pulls++;this.clock+=n;
    this.windowLeft-=n;if(this.windowLeft<=0){this.windowLeft+=this.window;this.regulate();}
  }
  // Start once the target and one packet are waiting, so the low-water mark begins at the target.
  // A lone short sound is not held for more than startWait.
  begin(n){
    const held=this.write-this.read;if(held<=0)return false;
    this.waited+=n;const start=this.target+this.packet;
    if(held<start&&this.waited<this.startWait)return false;
    if(held>start)this.read=this.write-start; // nothing is playing yet, so this is not heard as a cut
    this.playing=true;this.waited=0;this.frac=0;this.speed=1;this.fadeIn=this.fade;this.spliceLeft=0;
    this.low=Infinity;this.windowLeft=this.window;
    return true;
  }
  // The audio ran out: fade what is left and wait for more.
  stop(outLeft,outRight,held){
    const n=outLeft.length,count=Math.min(n,held),fade=Math.min(count,this.fade),size=this.size;
    for(let i=0;i<n;i++){
      if(i>=count){outLeft[i]=0;outRight[i]=0;continue;}
      const at=(this.read+i)%size,g=i<count-fade?1:(count-1-i)/fade;
      outLeft[i]=this.left[at]*g;outRight[i]=this.right[at]*g;
    }
    this.read=this.write;this.frac=0;this.speed=1;this.spliceLeft=0;this.fadeIn=0;
    this.playing=false;this.waited=0;this.emptyAt=this.clock+count;
  }
  // The first packet after the audio ran out, `gap` frames later.
  resume(gap){
    // The stream itself stopped (paused, or view switched): that says nothing about arrival times.
    if(gap>this.streamGap){this.lows.length=0;return;}
    // Late audio: a dip `gap` below empty. Hold enough to have covered it, and restart there.
    this.underruns++;
    const typical=this.lows.length>=3?this.typical():this.target;
    let worst=-gap;for(const low of this.lows)worst=Math.min(worst,low-this.removed);
    const target=this.safety+Math.max(0,Math.min(this.spreadCap,typical-worst));
    this.remember(this.removed-gap);
    this.removed+=typical-target;this.target=target;
  }
  remember(low){this.lows.push(low);if(this.lows.length>HISTORY)this.lows.shift();}
  typical(){const recent=this.lows.slice(-RECENT).sort((a,b)=>a-b);return recent[recent.length>>1]-this.removed;}
  // Take `frames` out, cross-fading from the old position. `known` when the stored marks should move with it.
  drop(frames,known){
    frames=Math.floor(frames);if(frames<=0)return;
    if(this.spliceLeft===0){this.spliceFrom=this.read;this.spliceLeft=this.splice;}
    this.read+=frames;this.frac=0;if(known)this.removed+=frames;
    this.drops++;this.dropped+=frames;
  }
  // Every half second: set the target from the recent dips and steer the usual low-water mark to it.
  regulate(){
    this.remember(this.low+this.removed);this.low=Infinity;
    const count=this.lows.length,typical=this.typical();
    let worst=Infinity;for(const low of this.lows)worst=Math.min(worst,low-this.removed);
    let spread=Math.max(0,Math.min(this.spreadCap,typical-worst));
    if(count<RECENT)spread=Math.max(spread,this.initialSpread);
    this.target=this.safety+spread;
    const error=typical-this.target;
    // Two half seconds in a row well above the target: audio piled up that the marks before it
    // know nothing about (the device stalled, or a burst trickled in). Drop it; older marks stay.
    const fresh=count>=2?Math.min(this.lows[count-1],this.lows[count-2])-this.removed-this.target:0;
    if(fresh>=this.skipAt&&fresh>error){
      const frames=Math.floor(fresh);this.drop(frames,true);
      for(let i=0;i<count-2;i++)this.lows[i]+=frames;
      this.speed=1;return;
    }
    if(error>=this.skipAt){this.drop(error,true);this.speed=1;return;}
    // Small differences, and the two computers' clocks drifting apart, are corrected by playing
    // up to 1.5% faster or 0.5% slower, which is not heard as a change of pitch.
    this.speed=Math.abs(error)<this.deadband?1:1+Math.max(-.005,Math.min(.015,error/this.sampleRate/2));
  }
  // Numbers for the diagnostic log; the per-second measures start over.
  stats(){
    const ms=frames=>Math.round(frames/this.sampleRate*10000)/10;
    const result={playing:this.playing,bufferMs:ms(this.pulls?this.fillSum/this.pulls:this.write-this.read),targetMs:ms(this.target),gapMs:ms(this.maxGap),speed:this.speed,underruns:this.underruns,drops:this.drops,droppedMs:ms(this.dropped),packets:this.packets};
    this.fillSum=0;this.pulls=0;this.maxGap=0;
    return result;
  }
}
if(typeof AudioWorkletProcessor==='function'&&typeof registerProcessor==='function'){
  registerProcessor('mac-lan-audio',class extends AudioWorkletProcessor{
    constructor(){
      super();this.buffer=new JitterBuffer(sampleRate);this.reported=0;this.spare=null;
      this.port.onmessage=e=>{if(e.data instanceof ArrayBuffer)this.buffer.push(new Int16Array(e.data,0,e.data.byteLength>>1));};
    }
    process(inputs,outputs){
      const output=outputs[0];if(!output||!output[0])return true;
      const left=output[0],right=output[1]??(this.spare??=new Float32Array(left.length));
      this.buffer.pull(left,right);
      if(currentFrame-this.reported>=sampleRate){this.reported=currentFrame;this.port.postMessage(this.buffer.stats());}
      return true;
    }
  });
}
