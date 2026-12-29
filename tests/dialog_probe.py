"""验证无提示的 COM 装配体切换与重建。"""
import argparse,time
from pathlib import Path
from real_helpers import Scenario

def main():
    p=argparse.ArgumentParser();p.add_argument('--dll',required=True);p.add_argument('--output',required=True);p.add_argument('--models',type=Path,required=True)
    args=p.parse_args()
    with Scenario(args.dll,args.output) as s:
        a=s.c.tool('sw_document_open',path=str(args.models/'双支承法兰轴系.SLDASM'),readOnly=False)['document']['document'];s.owned.append(a)
        d=s.c.tool('sw_document_open',path=str(args.models/'精密衬套.SLDPRT'),readOnly=False)['document']['document'];s.owned.append(d);s.active(d)
        dim=next(x for f in s.c.tool('sw_features',document=d) for x in f['dimensions'] if abs(x['systemValue']-.02398)<1e-10)
        s.c.tool('sw_dimension_set',document=d,name=dim['localName'],value=24)
        s.active(d);s.c.tool('sw_dimension_set',document=d,name=dim['localName'],value=23.98)
        start=time.monotonic();activated=s.active(a);elapsed=time.monotonic()-start
        status=s.c.tool('sw_session_status')
        s.check('新激活策略不询问用户',activated['rebuildPolicy']=='deferred_to_validation' and not status['potentiallyBlocked'] and status.get('blockingDialogCount',0)==0,dict(elapsedSeconds=elapsed,activation=activated,status=status))
        v=s.c.tool('sw_validate',document=a)
        s.check('延后重建后装配仍完整约束',v['rebuild'] and v['assembly']['allActiveComponentsConstrained'])
        s.close(a);s.close(d)

if __name__=='__main__':main()
