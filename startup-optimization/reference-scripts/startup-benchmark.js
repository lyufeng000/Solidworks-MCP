'use strict';
const t0=Date.now(),listeners=[];let lastModuleMs=0,complete=false,coreMs=null;
function report(x){send(Object.assign({ms:Date.now()-t0},x));}
const observer=Process.attachModuleObserver({onAdded(m){
 if(complete)lastModuleMs=Date.now()-t0;
 if(m.name.toLowerCase()!=='sldappu.dll')return;
 listeners.push(Interceptor.attach(m.getExportByName('?iInitInstance@CAmApp@@QEAAHXZ'),{onEnter(){this.t=Date.now();},onLeave(){coreMs=Date.now()-this.t;report({event:'core_end',duration_ms:coreMs});}}));
 listeners.push(Interceptor.attach(m.getExportByName('?startup_SetHKCUForRenameFiles@CAmApp@@AEAAHXZ'),{onLeave(){complete=true;report({event:'startup_end'});
  setTimeout(()=>report({event:'settled',last_module_ms:lastModuleMs,modules:Process.enumerateModules().map(m=>m.name).sort()}),1000);
 }}));
}});
report({event:'ready',pid:Process.id});
