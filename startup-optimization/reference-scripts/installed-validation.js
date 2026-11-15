const MODE="baseline",INPLACE=false;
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

const gd=Process.getModuleByName('gdi32.dll');
const pixelVerifier=new CModule(`
typedef unsigned int U;
extern void *CreateCompatibleDC(void *);
extern void *CreateDIBSection(void *,void *,U,void **,void *,U);
extern void *SelectObject(void *,void *);
extern int DeleteObject(void *);
extern int DeleteDC(void *);
extern int GdiFlush(void);
extern int ImageList_Draw(void *,int,void *,int,int,U);
typedef struct {U size;int width,height;unsigned short planes,bits;U compression,sizeImage;int xppm,yppm;U used,important;U colors[3];} BI;
void verify(void *list,int width,int height,int count,U *result) {
 BI bi={0}; bi.size=40;bi.width=width;bi.height=-height;bi.planes=1;bi.bits=32;
 void *dc=CreateCompatibleDC(0); unsigned char *bits=0;
 void *bm=CreateDIBSection(dc,&bi,0,(void **)&bits,0,0);
 if(!dc||!bm||!bits){result[2]=0xffffffff;return;}
 void *prev=SelectObject(dc,bm); U h1=2166136261U,h2=0x9e3779b9U,fail=0;
 int size=width*height*4;
 for(int i=0;i<count;i++)for(int bg=0;bg<2;bg++) {
  for(int j=0;j<size;j++)bits[j]=bg?255:0;
  if(!ImageList_Draw(list,i,dc,0,0,1))fail++;
  GdiFlush();
  for(int j=0;j<size;j++){h1=(h1^bits[j])*16777619U;h2=(h2^bits[j])*2246822519U;}
 }
 SelectObject(dc,prev);DeleteObject(bm);DeleteDC(dc);
 result[0]=h1;result[1]=h2;result[2]=fail;
}
`,{CreateCompatibleDC:gd.getExportByName('CreateCompatibleDC'),CreateDIBSection:gd.getExportByName('CreateDIBSection'),SelectObject:gd.getExportByName('SelectObject'),DeleteObject:gd.getExportByName('DeleteObject'),DeleteDC:gd.getExportByName('DeleteDC'),GdiFlush:gd.getExportByName('GdiFlush'),ImageList_Draw:Process.getModuleByName('comctl32.dll').getExportByName('ImageList_Draw')});
const verifyNative=new NativeFunction(pixelVerifier.verify,'void',['pointer','int','int','int','pointer']);
function verifyImages(rows){const items=[];for(const r of rows){const count=getCount(ptr(r.handle));if(count<100)continue;const result=Memory.alloc(12);verifyNative(ptr(r.handle),r.cx,r.cy,count,result);items.push({cx:r.cx,cy:r.cy,count,hash1:result.readU32(),hash2:result.add(4).readU32(),failures:result.add(8).readU32()});}emit({event:'pixel_verification',items});}

const toolbars=new Map();let fastUpdates=0,slowUpdates=0;
const sendW=new NativeFunction(Process.getModuleByName('user32.dll').getExportByName('SendMessageW'),'pointer',['pointer','uint','pointer','pointer']);
const tbInfo=Memory.alloc(48),tbCheck=Memory.alloc(32);
const toolbarObserver=Process.attachModuleObserver({onAdded(m){
 if(m.name.toLowerCase()!=='sldxtkitu.dll')return;
 hooks.push(Interceptor.attach(m.base.add(0x17d60),{onEnter(a){const h=a[0].add(0x40).readPointer();if(!toolbars.has(h.toString()))toolbars.set(h.toString(),toolbars.size);}}));
 if(!INPLACE)return;
 hooks.push(Interceptor.attach(m.base.add(0x17dfa),{onEnter(){
  const a=this.context.rsp.add(0x50),b=this.context.rdi;
  if((b.add(9).readU8()&1)!==0 || a.readU64().compare(b.readU64())!==0 || a.add(9).readU8()!==b.add(9).readU8() || !a.add(16).readPointer().equals(b.add(16).readPointer()) || !a.add(24).readPointer().equals(b.add(24).readPointer())){slowUpdates++;return;}
  tbInfo.writeByteArray(new Uint8Array(48));tbInfo.writeU32(48);tbInfo.add(4).writeU32(0x80000004);tbInfo.add(16).writeU8(b.add(8).readU8());
  const h=this.context.rsi.add(0x40).readPointer(),idx=this.context.rbp;
  const ok=sendW(h,0x440,idx,tbInfo);
  if(ok.isNull()){slowUpdates++;return;}
  if(sendW(h,0x417,idx,tbCheck).isNull()||tbCheck.add(8).readU8()!==b.add(8).readU8()){slowUpdates++;return;}
  fastUpdates++;this.context.rip=m.base.add(0x17e24);
 }}));
}});
function snapshotToolbars(){const result=[],button=Memory.alloc(32),rect=Memory.alloc(16);
 for(const [handle,order] of toolbars){const h=ptr(handle),n=sendW(h,0x418,ptr(0),ptr(0)).toInt32();if(n<0||n>500)continue;const buttons=[];
  for(let i=0;i<n;i++){button.writeByteArray(new Uint8Array(32));rect.writeByteArray(new Uint8Array(16));sendW(h,0x417,ptr(i),button);sendW(h,0x41d,ptr(i),rect);buttons.push({image:button.readS32(),id:button.add(4).readS32(),state:button.add(8).readU8(),style:button.add(9).readU8(),dataNull:button.add(16).readPointer().isNull(),stringIndex:button.add(24).readPointer().compare(ptr(65536))<0?button.add(24).readPointer().toString():'pointer',rect:[rect.readS32(),rect.add(4).readS32(),rect.add(8).readS32(),rect.add(12).readS32()]});}
  result.push({order,n,buttons});
 }
 emit({event:'toolbar_snapshot',inplace:INPLACE,fastUpdates,slowUpdates,items:result});
}
setTimeout(snapshotToolbars,8000);

setTimeout(()=>{
 const m=Process.getModuleByName('sldxtkitu.dll'),baseOut=Memory.alloc(8);
 const lookup=new NativeFunction(Process.getModuleByName('ntdll.dll').getExportByName('RtlLookupFunctionEntry'),'pointer',['uint64','pointer','pointer']);
 const row=lookup(uint64(m.base.add(0x24280).toString()),baseOut,ptr(0));
 emit({event:'native_unwind',found:!row.isNull(),begin:row.isNull()?null:row.readU32(),end:row.isNull()?null:row.add(4).readU32(),unwind:row.isNull()?null:row.add(8).readU32(),base_matches:baseOut.readPointer().equals(m.base)});
},7500);

