"""导引建模实机测试的草图与特征读回辅助。"""
import math
from mechanical import anchor
from advanced import positioned_circle


def plane(s,d,index,offset=0):
    base=[f['handle'] for f in s.c.tool('sw_features',document=d) if f['type']=='RefPlane'][index]
    if abs(offset)<1e-12:return base
    return s.c.tool('sw_reference_plane',document=d,reference=base,offsetMm=abs(offset),reverse=offset<0)['feature']['ref']


def begin_world(s,d,support,points):
    sk=s.c.tool('sw_sketch_begin',document=d,support=support)['sketch']['ref']
    local=s.world_points(d,sk,points)
    s.check('草图世界坐标确实位于基准面',all(abs(p[2])<1e-7 for p in local),local)
    return sk,local


def rectangle(s,d,support,a,b):
    sk,pts=begin_world(s,d,support,[a,b])
    lines=s.c.tool('sw_sketch_entities',document=d,entities=[{'kind':'rectangle','start':pts[0][:2],'end':pts[1][:2]}])['entities'][0]['objects']
    p=s.api(lines[0]['ref'],'ISketchLine','GetStartPoint2',d)['ref'];anchor(s,d,p,s.point(p,d)[:2])
    return s.full(d)


def circle(s,d,support,center,r):
    sk,pts=begin_world(s,d,support,[center]);positioned_circle(s,d,r,pts[0][:2]);return s.full(d)


def line(s,d,support,a,b):
    sk,pts=begin_world(s,d,support,[a,b]);sm=s.api(d,'IModelDoc2','SketchManager',operation='get')['ref']
    old=s.api(sm,'ISketchManager','AddToDB',operation='get')
    try:
        s.api(sm,'ISketchManager','AddToDB',d,operation='set',value=True)
        a,b=pts;seg=s.api(sm,'ISketchManager','CreateLine',d,X1=a[0]/1000,Y1=a[1]/1000,Z1=0,X2=b[0]/1000,Y2=b[1]/1000,Z2=0)['ref']
    finally:s.api(sm,'ISketchManager','AddToDB',d,operation='set',value=old)
    origin=s.origin(d)
    for member,xy in [('GetStartPoint2',a),('GetEndPoint2',b)]:
        p=s.api(seg,'ISketchLine',member,d)['ref'];anchor(s,d,p,xy[:2])
        if abs(xy[0])+abs(xy[1])<1e-8:s.c.tool('sw_sketch_relation',document=d,entities=[origin,p],relation='sgCOINCIDENT')
        elif abs(xy[0])<1e-8:s.c.tool('sw_sketch_relation',document=d,entities=[origin,p],relation='sgVERTICALPOINTS2D')
        elif abs(xy[1])<1e-8:s.c.tool('sw_sketch_relation',document=d,entities=[origin,p],relation='sgHORIZONTALPOINTS2D')
    return s.full(d)


def arc(s,d,support,center,start,end):
    sk,pts=begin_world(s,d,support,[center,start,end])
    a,b,c=pts;cross=(b[0]-a[0])*(c[1]-a[1])-(b[1]-a[1])*(c[0]-a[0])
    sm=s.api(d,'IModelDoc2','SketchManager',operation='get')['ref'];old=s.api(sm,'ISketchManager','AddToDB',operation='get')
    try:
        s.api(sm,'ISketchManager','AddToDB',d,operation='set',value=True)
        segment=s.api(sm,'ISketchManager','CreateArc',d,XC=a[0]/1000,YC=a[1]/1000,Zc=0,
            X1=b[0]/1000,Y1=b[1]/1000,Z1=0,X2=c[0]/1000,Y2=c[1]/1000,Z2=0,Direction=-1 if cross<0 else 1)['ref']
    finally:s.api(sm,'ISketchManager','AddToDB',d,operation='set',value=old)
    cp=s.api(segment,'ISketchArc','GetCenterPoint2',d)['ref'];startp=s.api(segment,'ISketchArc','GetStartPoint2',d)['ref'];endp=s.api(segment,'ISketchArc','GetEndPoint2',d)['ref']
    anchor(s,d,cp,a[:2]);origin=s.origin(d)
    if abs(a[1])<1e-8:s.c.tool('sw_sketch_relation',document=d,entities=[origin,cp],relation='sgHORIZONTALPOINTS2D')
    if abs(a[0])<1e-8:s.c.tool('sw_sketch_relation',document=d,entities=[origin,cp],relation='sgVERTICALPOINTS2D')
    s.c.tool('sw_sketch_relation',document=d,entities=[cp,startp],relation='sgHORIZONTALPOINTS2D')
    s.c.tool('sw_dimension_add',document=d,entities=[segment],positionMm=[40,30,0],value=math.dist(a,b),dimensionType=5)
    s.c.tool('sw_dimension_add',document=d,entities=[cp,endp],positionMm=[40,30,0],value=abs(c[1]-a[1]),dimensionType=12)
    s.check('导引圆弧在自动补尺寸前完全约束',s.api(sk,'ISketch','GetConstrainedStatus',d)==3)
    return s.full(d)


def definition(s,d,feature,interface,guide_count,closed=None,profile_count=None):
    data=s.api(feature,'IFeature','GetDefinition',d)['ref']
    s.check('读取特征定义引用',s.api(data,interface,'AccessSelections',d,TopDoc={'$ref':d},Component=None))
    try:
        guides=s.api(data,interface,'GetGuideCurvesCount',d)
        s.check('导引曲线数量读回',guides==guide_count,{'actual':guides,'expected':guide_count})
        if closed is not None:s.check('闭合标志读回',s.api(data,interface,'Close',operation='get')==closed)
        if profile_count is not None:s.check('截面数量读回',s.api(data,interface,'GetProfileCount',d)==profile_count)
    finally:s.api(data,interface,'ReleaseSelectionAccess',d)


