"""实机验收公共辅助：独立几何断言、API 签名检查和测试文档生命周期。"""
import base64
import hashlib
import json
import math
import time
from pathlib import Path
from mcp_client import Client


class Scenario:
    def __init__(self, dll, output):
        self.output = Path(output)
        if (self.output.parent / 'stop-requested').exists():
            raise RuntimeError('已请求在套件边界停止验收；当前套件未连接或修改 SOLIDWORKS。')
        self.output.mkdir(parents=True, exist_ok=False)
        self.c = Client(Path(dll), self.output / 'server.log')
        self.dll_sha256 = hashlib.sha256(Path(dll).read_bytes()).hexdigest()
        self.checks, self.owned = [], []
        self.started = time.monotonic()
        self.original = None
        self.before = []
        self.failure = None
        self.signatures = {}
        self.precision_observations = []
        self.geometry_observations = []

    def __enter__(self):
        self.connection = self.c.tool('sw_connect', launch=True)
        self.before = self.c.tool('sw_documents')
        self.original = next((d['document'] for d in self.before if d['active']), None)
        return self

    def check(self, name, passed, details=None):
        row = dict(name=name, passed=bool(passed), details=details)
        self.checks.append(row)
        print(json.dumps(row, ensure_ascii=False), flush=True)
        if not passed:
            raise AssertionError(name)

    def near(self, name, actual, expected, tolerance=1e-5):
        self.check(name, math.isfinite(actual) and abs(actual-expected) <= tolerance,
            dict(actual=actual, expected=expected, absoluteError=abs(actual-expected), tolerance=tolerance))

    def api(self, handle, interface, member, document=None, operation='call', **arguments):
        key = (interface, member)
        if key not in self.signatures:
            self.signatures[key] = self.c.tool('sw_api_describe', type=interface, member=member)
        return self.c.tool('sw_api_invoke', handle=handle, interfaceName=interface, member=member,
            operation=operation, arguments=arguments, expectedDocument=document)['value']

    def new(self, kind='part'):
        d = self.c.tool('sw_document_new', kind=kind)['document']
        self.owned.append(d)
        return d

    def active(self, document):
        return self.c.tool('sw_document_activate', document=document)

    def close(self, document):
        self.c.tool('sw_document_close', document=document, discardChanges=True)
        self.owned.remove(document)

    def feature(self, d, name):
        return next(f for f in self.c.tool('sw_features', document=d) if f['name']==name)

    def dimensions(self, d):
        return {x['name']:x['systemValue'] for f in self.c.tool('sw_features',document=d) for x in f['dimensions']}

    def validate(self, d, label, volume=None, box=None, fully=True):
        v = self.c.tool('sw_validate', document=d)
        self.check(label+' 重建无错误', v['rebuild'] and not v['featureIssues'], v['featureIssues'])
        if fully:
            self.check(label+' 草图完全约束', v['allSketchesFullyConstrained'], v['sketches'])
        if volume is not None:
            self.check(label+' 单实体', v['solidBodies']==1)
            self.near(label+' 体积 mm³', v['volumeMm3'], volume, 1e-4)
        if box is not None:
            actual = v['exactBoxesMm'][0]
            self.check(label+' 极值包围盒 mm', len(actual)==6 and all(abs(a-b)<=1e-7 for a,b in zip(actual,box)), dict(actual=actual,expected=box))
        return v

    def full(self, d, relation_mask=0):
        result = self.c.tool('sw_sketch_fully_define',document=d,relationMask=relation_mask)
        self.check('草图完成时完全约束',result['constrainedStatus']==3,result)
        return self.c.tool('sw_sketch_end',document=d)['feature']['ref']

    def point(self, handle, d):
        return [self.api(handle,'ISketchPoint',axis,d,operation='get')*1000 for axis in ['X','Y','Z']]

    def origin(self, d):
        f = next(f for f in self.c.tool('sw_features',document=d) if f['type']=='OriginProfileFeature')
        sk = self.api(f['handle'],'IFeature','GetSpecificFeature2',d)['ref']
        return self.api(sk,'ISketch','GetSketchPoints2',d)[0]['ref']

    def diameter(self,d,circle,value,position=(0,-20,0)):
        return self.c.tool('sw_dimension_add',document=d,entities=[circle],positionMm=list(position),value=value,dimensionType=6)

    def circle(self,d,r,center=(0,0)):
        return self.c.tool('sw_sketch_entities',document=d,entities=[{'kind':'circle','center':list(center),'radiusMm':r}])['entities'][0]['objects']['ref']

    def disc(self,d,r,depth,name,cut=False):
        self.c.tool('sw_sketch_begin',document=d)
        circle=self.circle(d,r)
        dim=self.diameter(d,circle,2*r)
        sk=self.full(d)
        feature=self.c.tool('sw_extrude',document=d,sketch=sk,depthMm=depth,cut=cut,reverse=cut,name=name)
        return dim,feature

    def world_points(self,d,sketch,points):
        transform=self.api(sketch,'ISketch','ModelToSketchTransform',d,operation='get')['ref']
        mu=self.api(self.connection['application']['ref'],'ISldWorks','GetMathUtility','session')['ref']
        result=[]
        for xyz in points:
            p=self.api(mu,'IMathUtility','CreatePoint','session',ArrayDataIn={'$array':'Double','items':[v/1000 for v in xyz]})['ref']
            q=self.api(p,'IMathPoint','MultiplyTransform','session',TransformObjIn={'$ref':transform})['ref']
            result.append([v*1000 for v in self.api(q,'IMathPoint','ArrayData',operation='get')])
        return result

    def faces(self,d):
        result=[]
        offset=0
        while True:
            page=self.c.tool('sw_geometry',document=d,kind='faces',offset=offset,limit=100)
            result.extend(page['items']); offset+=len(page['items'])
            if offset>=page['total']: return result

    def planar(self,d,z,normal=None):
        # 放样端面的近似包围盒可膨胀约 0.01 mm；用解析平面原点定位，不放宽容差。
        rows=[]
        for f in self.faces(d):
            if not f['normal'] or abs(abs(f['normal'][2])-1)>=1e-8:continue
            if normal is not None and abs(f['normal'][2]-normal)>=1e-8:continue
            params=self.api(f['surface']['ref'],'ISurface','PlaneParams',operation='get')
            if abs(params[5]*1000-z)<1e-7:rows.append(f)
        if not rows: raise RuntimeError(f'找不到 z={z} 的平面')
        return max(rows,key=lambda f:f['areaMm2'])['handle']

    def cylinder(self,d,r,center=None):
        self.active(d)
        matches=[]
        for f in self.faces(d):
            surface=f['surface']['ref']
            if self.api(surface,'ISurface','IsCylinder',d):
                p=self.api(surface,'ISurface','CylinderParams',d,operation='get')
                if abs(p[6]*1000-r)<1e-6 and (center is None or all(abs(p[i]*1000-center[i])<1e-5 for i in range(2))):
                    matches.append(f)
        if not matches: raise RuntimeError(f'找不到 R={r}, center={center} 的圆柱面')
        return max(matches,key=lambda f:f['areaMm2'])['handle']

    def capture(self,d,name):
        path=self.output/(name+'.bmp')
        result=self.c.request('tools/call',{'name':'sw_view_capture','arguments':{'document':d,'path':str(path)}})
        body=result.get('structuredContent') or json.loads(result['content'][0]['text'])
        images=[x for x in result['content'] if x['type']=='image']
        self.c.calls.append({'tool':'sw_view_capture','arguments':{'document':d,'path':str(path)},'response':body,'isError':result.get('isError',False),'imageCount':len(images)})
        self.check(name+' 视图输出',not result.get('isError') and len(images)==1)
        (self.output/(name+'.png')).write_bytes(base64.b64decode(images[0]['data']))

    def __exit__(self,typ,error,traceback):
        self.failure=repr(error) if error else None
        if error: print('失败：'+self.failure,flush=True)
        for d in reversed(self.owned.copy()):
            try: self.close(d)
            except Exception as e: self.checks.append({'name':'关闭测试文档','passed':False,'details':str(e)})
        if self.original:
            try: self.active(self.original)
            except Exception as e: self.checks.append({'name':'恢复原文档','passed':False,'details':str(e)})
        try:
            after=self.c.tool('sw_documents')
            initial={(d['path'],d['title'],d['dirty']) for d in self.before}
            final={(d['path'],d['title'],d['dirty']) for d in after}
            self.checks.append({'name':'原文档集合和修改标志保持','passed':initial==final,'details':{'before':self.before,'after':after}})
        except Exception as e: self.checks.append({'name':'文档状态核对','passed':False,'details':str(e)})
        self.c.stop()
        success=self.failure is None and all(c['passed'] for c in self.checks)
        volume_success=all(r['passed'] for r in self.precision_observations)
        geometry_success=all(r['passed'] for r in self.geometry_observations)
        precision_success=volume_success and geometry_success
        (self.output/'result.json').write_text(json.dumps({'success':success and precision_success,'functionalSuccess':success,'strictVolumePassed':volume_success,'strictGeometryPassed':geometry_success,'failure':self.failure,'binarySha256':self.dll_sha256,'elapsedSeconds':time.monotonic()-self.started,'checks':self.checks,'precisionObservations':self.precision_observations,'geometryObservations':self.geometry_observations,'calls':self.c.calls},ensure_ascii=False,indent=2),encoding='utf-8')
        if not success and error is None: raise AssertionError('清理或文档保护检查失败')
        if success and not precision_success: raise SystemExit(2)
        return False
