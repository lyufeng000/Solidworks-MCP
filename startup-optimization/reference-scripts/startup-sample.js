'use strict';
const origin=Date.now(),samples=[],hooks=[];let mainId=0,active=false,frameDepth=0,sampleTimer=null;
const kernel=Process.getModuleByName('kernel32.dll');
const getTimes=new NativeFunction(kernel.getExportByName('GetThreadTimes'),'int',['pointer','pointer','pointer','pointer','pointer']);
function cpuMs(){const b=Memory.alloc(32);if(!getTimes(ptr(-2),b,b.add(8),b.add(16),b.add(24)))return null;return (Number(b.add(16).readU64().toString())+Number(b.add(24).readU64().toString()))/10000;}
function emit(x){send(Object.assign({ms:Date.now()-origin},x));}
const obs=Process.attachModuleObserver({onAdded(m){if(m.name.toLowerCase()!=='sldappu.dll')return;
 hooks.push(Interceptor.attach(m.getExportByName('?iInitInstance@CAmApp@@QEAAHXZ'),{
  onEnter(){mainId=this.threadId;active=true;this.t=Date.now();this.cpu=cpuMs();sampleTimer=setInterval(()=>{
    if(!active||samples.length>=1000)return;
    try{const th=Process.enumerateThreads().find(t=>t.id===mainId);if(th)samples.push({ms:Date.now()-origin,frame:frameDepth>0,state:th.state,pc:th.context.pc.toString()});}catch(e){emit({event:'sample_error',error:String(e)});}
  },10);},
  onLeave(){active=false;if(sampleTimer)clearInterval(sampleTimer);emit({event:'core_end',duration_ms:Date.now()-this.t,cpu_ms:cpuMs()-this.cpu});emit({event:'samples',samples});emit({event:'modules',modules:Process.enumerateModules().map(m=>({name:m.name,path:m.path,base:m.base.toString(),size:m.size}))});}
 }));
}});
hooks.push(Interceptor.attach(Process.getModuleByName('user32.dll').getExportByName('CreateWindowExW'),{
 onEnter(){this.tracked=active&&this.threadId===mainId;if(this.tracked){frameDepth++;this.top=frameDepth===1;this.t=Date.now();this.cpu=cpuMs();}},
 onLeave(){if(this.tracked){frameDepth--;if(this.top)emit({event:'window',duration_ms:Date.now()-this.t,cpu_ms:cpuMs()-this.cpu});}}
}));
emit({event:'ready',pid:Process.id});
