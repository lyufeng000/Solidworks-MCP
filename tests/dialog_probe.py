"""可选人工 UI 配合的回归：复现旧重建提示，验证 COM 阻塞时仍能独立读到窗口。"""
import argparse,time
from pathlib import Path
from real_helpers import Scenario

def main():
    p=argparse.ArgumentParser();p.add_argument('--dll',required=True);p.add_argument('--output',required=True);p.add_argument('--models',type=Path,required=True)
    p.add_argument('--probe-legacy-prompt',action='store_true',help='明确复现旧提示，需在 UI 选择重建；默认只测无提示路径')
    args=p.parse_args()
    with Scenario(args.dll,args.output) as s:
        a=s.c.tool('sw_document_open',path=str(args.models/'双支承法兰轴系.SLDASM'),readOnly=False)['document']['document'];s.owned.append(a)
        d=s.c.tool('sw_document_open',path=str(args.models/'精密衬套.SLDPRT'),readOnly=False)['document']['document'];s.owned.append(d);s.active(d)
        dim=next(x for f in s.c.tool('sw_features',document=d) for x in f['dimensions'] if abs(x['systemValue']-.02398)<1e-10)
        s.c.tool('sw_dimension_set',document=d,name=dim['localName'],value=24)
        title=next(x['title'] for x in s.c.tool('sw_documents') if x['document']==a)
        if args.probe_legacy_prompt:
            print('将用旧 swUserDecision 参数复现真实装配重建提示；等待独立监测至少三秒后再处理 UI。',flush=True)
            s.api(s.connection['application']['ref'],'ISldWorks','ActivateDoc3','session',Name=title,UseUserPreferences=False,Option=0)
            events=[e for e in s.c.monitor_events if e['status'].get('potentiallyBlocked')]
            s.check('COM 阻塞期间捕获真实重建提示',bool(events),events)
            s.check('真实重建提示表现为阻塞模态弹窗',any(e['status'].get('blockingDialogCount',0)>0 or any(w.get('blockedOwner') for w in e['status'].get('windows',[])) for e in events),events)
            s.check('状态查询与被阻塞调用并行',any(e['status']['comOperationRunning'] for e in events))
        s.active(d);s.c.tool('sw_dimension_set',document=d,name=dim['localName'],value=23.98)
        start=time.monotonic();activated=s.active(a);elapsed=time.monotonic()-start
        status=s.c.tool('sw_session_status')
        s.check('新激活策略不询问用户',activated['rebuildPolicy']=='deferred_to_validation' and not status['potentiallyBlocked'] and status.get('blockingDialogCount',0)==0,dict(elapsedSeconds=elapsed,activation=activated,status=status))
        v=s.c.tool('sw_validate',document=a)
        s.check('延后重建后装配仍完整约束',v['rebuild'] and v['assembly']['allActiveComponentsConstrained'])
        s.close(a);s.close(d)

if __name__=='__main__':main()
