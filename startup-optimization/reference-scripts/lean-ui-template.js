'use strict';
const origin=Date.now(), hooks=[], lists=[];
function emit(x){send(Object.assign({ms:Date.now()-origin,mode:MODE},x));}
const com=Process.getModuleByName('comctl32.dll');
const getCount=new NativeFunction(com.getExportByName('ImageList_GetImageCount'),'int',['pointer']);
const obs=Process.attachModuleObserver({onAdded(m){
 if(m.name.toLowerCase()==='slduiu.dll'&&(MODE==='native'||MODE==='combined')){
  for(const [rva,old,value] of [[0x42fd95,5,128],[0x42fd9d,100,4096]]){
   if(m.base.add(rva).readU32()!==old)throw new Error('capacity patch version mismatch');
   Memory.patchCode(m.base.add(rva),4,p=>p.writeU32(value));
  }
  emit({event:'capacity_patch_applied'});
 }
 if(m.name.toLowerCase()!=='sldappu.dll')return;
 if(MODE==='combined'){
  const at=m.base.add(0x66776d),end=m.base.add(0x6677da);
  Memory.patchCode(at,0x6d,p=>{
   const w=new X86Writer(p,{pc:at});
   w.putBytes([0x48,0x8b,0x4e,0x40,0xba,0x04,0x04,0,0,0x4d,0x63,0xc6,0x45,0x0f,0xb7,0xcf]);
   w.putBytes([0xff,0x15]); w.putBytes(Array.from(new Uint8Array(new Int32Array([m.base.add(0x930890).sub(at.add(22)).toInt32()]).buffer)));
   w.putBytes([0x83,0xf8,0x01,0x40,0x0f,0x94,0xc5,0x33,0xdb]);
   w.putJmpAddress(end); w.flush();
  });
  emit({event:'hide_lookup_patch_applied'});
 }
 for(const e of m.enumerateExports().filter(e=>e.type==='function'&&/\?startup_|\?iInitInstance@CAmApp/.test(e.name))){
  try { hooks.push(Interceptor.attach(e.address,{onEnter(){this.t=Date.now();},onLeave(){emit({event:'stage',name:e.name,duration_ms:Date.now()-this.t});
   if(e.name==='?startup_SetHKCUForRenameFiles@CAmApp@@AEAAHXZ'){
    emit({event:'startup_end'});
    emit({event:'lists',items:lists.map(r=>({...r,count:getCount(ptr(r.handle))}))});
    setTimeout(()=>{emit({event:'modules',names:Process.enumerateModules().map(x=>x.name).sort()});if(typeof verifyImages==='function')verifyImages(lists);},500);
   }
  }})); } catch(err) { emit({event:'hook_skipped',name:e.name,error:String(err)}); }
 }
 hooks.push(Interceptor.attach(m.base.add(0x300940),{onEnter(){this.t=Date.now();},onLeave(){emit({event:'frame_helper',duration_ms:Date.now()-this.t});}}));
}});
hooks.push(Interceptor.attach(com.getExportByName('ImageList_Create'),{onEnter(a){this.r=null;const initial=a[3].toInt32(),grow=a[4].toInt32();
 if(a[2].toUInt32()===33&&((initial===100&&grow===5)||(initial===0&&grow===10)||(initial===4096&&grow===128))){
  this.r={cx:a[0].toInt32(),cy:a[1].toInt32(),initial,grow};
  if(initial===100) emit({event:'large_list_stack',frames:Thread.backtrace(this.context,Backtracer.ACCURATE).map(a=>{const m=Process.findModuleByAddress(a);return m?m.name+'+'+a.sub(m.base):a.toString();})});
  if(MODE==='capacity'){a[3]=ptr(initial===100?4096:2048);a[4]=ptr(128);}
 }
},onLeave(r){if(this.r){this.r.handle=r.toString();lists.push(this.r);}}}));
emit({event:'ready',pid:Process.id});
