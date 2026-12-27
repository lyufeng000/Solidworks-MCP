"""MCP 事件音效作用域：成功、失败、用户原本关闭及保存重开后的偏好恢复。"""
import argparse,math
from pathlib import Path
from real_helpers import Scenario

def main():
    p=argparse.ArgumentParser();p.add_argument('--dll',required=True);p.add_argument('--output',required=True);args=p.parse_args()
    with Scenario(args.dll,args.output) as s:
        app=s.connection['application']['ref']
        def get():return s.api(app,'ISldWorks','GetUserPreferenceToggle','session',UserPreferenceToggle=515)
        def set_value(value):s.api(app,'ISldWorks','SetUserPreferenceToggle','session',UserPreferenceValue=515,OnFlag=value)
        initial=get()
        try:
            set_value(True)
            d=s.new();s.check('新建后恢复原声音设置',get())
            s.disc(d,5,10,'声音作用域校验圆柱')
            s.validate(d,'声音作用域实体',math.pi*250,[-5,-5,0,5,5,10])
            s.check('建模及验证后恢复原声音设置',get())
            s.c.tool('sw_document_save',document=d,path=str(s.output/'不应生成.invalid'),expect_error=True)
            s.check('失败后仍恢复声音设置',get() and not (s.output/'不应生成.invalid').exists())
            path=s.output/'事件音效校验件.SLDPRT';s.c.tool('sw_document_save',document=d,path=str(path));s.close(d)
            d=s.c.tool('sw_document_open',path=str(path),readOnly=False)['document']['document'];s.owned.append(d);s.active(d)
            s.check('保存重开后恢复原声音设置',get())
            s.validate(d,'保存重开实体',math.pi*250)
            set_value(False);s.c.tool('sw_validate',document=d)
            s.check('原本关闭的事件音效保持关闭',not get())
            set_value(True)
            # 通用 API 的 call 同样走静音作用域；显式偏好读写例外，避免覆盖用户意图。
            s.api(d,'IModelDoc2','ForceRebuild3',d,TopOnly=False)
            s.check('通用重建调用后恢复原声音设置',get())
        finally:
            set_value(initial);s.check('原始偏好最终恢复',get()==initial)

if __name__=='__main__':main()
