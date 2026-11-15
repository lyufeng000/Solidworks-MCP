'use strict';
const t0=Date.now(),hooks=[],stats={},callers={},resources={};let active=false,tid=0;
function emit(x){send(Object.assign({ms:Date.now()-t0},x));}
function short(a){const m=Process.findModuleByAddress(a);return m?m.name+'+'+a.sub(m.base):a.toString();}
function hook(mod,name,mode){const m=Process.findModuleByName(mod);const a=m?.findExportByName(name);if(!a)return;
 try{hooks.push(Interceptor.attach(a,{
  onEnter(args){this.use=active&&this.threadId===tid;if(!this.use)return;this.t=Date.now();this.parent=this.returnAddress.toString();
   if(mode==='resource')this.key=args[0].toString()+':'+args[1].toString()+':'+args[2].toString();
  },
  onLeave(){if(!this.use)return;const dt=Date.now()-this.t;const s=stats[name]||(stats[name]={calls:0,total_ms:0,max_ms:0});s.calls++;s.total_ms+=dt;s.max_ms=Math.max(s.max_ms,dt);
   const k=name+'@'+this.parent;const c=callers[k]||(callers[k]={api:name,address:this.parent,calls:0,total_ms:0});c.calls++;c.total_ms+=dt;
   if(this.key){const k=name+':'+this.key;resources[k]=(resources[k]||0)+1;}
  }
 }));}catch(e){emit({event:'hook_error',name,error:String(e)});}
}
const observer=Process.attachModuleObserver({onAdded(m){if(m.name.toLowerCase()!=='sldappu.dll')return;
 hooks.push(Interceptor.attach(m.getExportByName('?iInitInstance@CAmApp@@QEAAHXZ'),{onEnter(){active=true;tid=this.threadId;this.t=Date.now();},onLeave(){active=false;emit({event:'core_end',duration_ms:Date.now()-this.t});emit({event:'api_stats',stats});emit({event:'callers',items:Object.values(callers).sort((a,b)=>b.total_ms-a.total_ms).slice(0,55).map(c=>({...c,caller:short(ptr(c.address))}))});emit({event:'resources',unique:Object.keys(resources).length,repeated:Object.entries(resources).filter(([k,v])=>v>1).sort((a,b)=>b[1]-a[1]).slice(0,30)});}}));
}});
for(const n of ['CreateWindowExW','SetWindowPos','MoveWindow','ShowWindow','SendMessageW','SendMessageTimeoutW','SetWindowLongPtrW','RedrawWindow','InvalidateRect','UpdateWindow','DrawIconEx','DrawTextW','LoadImageW','LoadIconW','LoadCursorW','GetSystemMetrics','SystemParametersInfoW'])hook('user32.dll',n,/^Load/.test(n)?'resource':'');
for(const n of ['LoadLibraryExW','FindResourceW','FindResourceExW','LoadResource','SizeofResource','GetModuleHandleW','GetProcAddress'])hook('kernel32.dll',n,/Resource/.test(n)?'resource':'');
for(const n of ['CreateDIBSection','CreateCompatibleBitmap','CreateCompatibleDC','BitBlt','StretchBlt','SelectObject','DeleteObject','GetObjectW','GetDeviceCaps','CreateFontIndirectW'])hook('gdi32.dll',n,'');
for(const n of ['RegOpenKeyExW','RegQueryValueExW','RegGetValueW','RegCloseKey'])hook('advapi32.dll',n,'');
for(const n of ['ImageList_Create','ImageList_Add','ImageList_Replace','ImageList_ReplaceIcon','ImageList_SetImageCount','ImageList_SetIconSize','ImageList_Destroy'])hook('comctl32.dll',n,'');
emit({event:'ready',pid:Process.id});
