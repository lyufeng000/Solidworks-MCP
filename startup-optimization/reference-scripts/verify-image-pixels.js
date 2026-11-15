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
