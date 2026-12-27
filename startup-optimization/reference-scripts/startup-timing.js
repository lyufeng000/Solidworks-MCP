'use strict';
const origin = Date.now();
const hooks = [];
const hooked = new Set();
function emit(x) { send(Object.assign({ms:Date.now()-origin,wall:Date.now()},x)); }
function hookStage(module, exp) {
  if(hooked.has(exp.address.toString())) return;
  hooked.add(exp.address.toString());
  try {
    hooks.push(Interceptor.attach(exp.address, {
      onEnter() { this.start=Date.now(); emit({event:'enter',name:exp.name,thread:this.threadId}); },
      onLeave() { emit({event:'leave',name:exp.name,thread:this.threadId,duration_ms:Date.now()-this.start}); }
    }));
  } catch(e) { emit({event:'hook_error',name:exp.name,error:String(e)}); }
}
const observer = Process.attachModuleObserver({onAdded(module) {
  if(module.name.toLowerCase()==='sldappu.dll') {
    const stages=module.enumerateExports().filter(e=>e.type==='function' && /\?startup_|\?iInitInstance@CAmApp/.test(e.name));
    stages.forEach(e=>hookStage(module,e));
    emit({event:'stages_hooked',count:stages.length,module:module.name});
  }
  if(/sldutu_libFNP|pdmsw|namespace\.dll|vbe7\.dll|libcef|swhtmlcontrol/i.test(module.name))
    emit({event:'module',name:module.name,path:module.path});
}});
const kernel=Process.getModuleByName('kernel32.dll');
for(const name of ['LoadLibraryW','LoadLibraryExW']) {
  const address=kernel.findExportByName(name);
  if(!address)continue;
  hooks.push(Interceptor.attach(address,{
    onEnter(args){this.start=Date.now();try{this.path=args[0].readUtf16String();}catch(e){this.path='unreadable';}this.caller=this.returnAddress;},
    onLeave(){const duration=Date.now()-this.start;if(duration>=30)emit({event:'load_library',api:name,path:this.path,duration_ms:duration,caller:DebugSymbol.fromAddress(this.caller).toString()});}
  }));
}
emit({event:'ready',pid:Process.id});
