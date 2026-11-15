"""发布审计：绑定当前二进制、源码、实机证据、历史文件和文档链接。"""
import argparse,hashlib,json,re
from pathlib import Path

def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()

def main():
    p=argparse.ArgumentParser();p.add_argument('--results',type=Path,required=True);args=p.parse_args()
    root=Path(__file__).resolve().parent.parent;results=args.results.resolve();s=json.loads((results/'summary.json').read_text(encoding='utf8'));checks=[]
    def check(name,passed,details=None):
        checks.append(dict(name=name,passed=bool(passed),details=details))
        if not passed:raise AssertionError(name)
    try:
        check('全部准入条件满足',s['fullAcceptancePassed'])
        check('44 个工具及十一套完整回归',s['directSuccessfulToolCount']==s['discoveredToolCount']==44 and len(s['suites'])==11)
        check('发布二进制匹配',sha(root/'artifacts/server/SolidworksMcp.dll')==s['binarySha256'])
        for name,digest in s['sourceSha256'].items():check('源码 '+name,sha(root/name)==digest)
        for name,digest in s['artifactSha256'].items():check('实测产物 '+name,sha(results/name)==digest)
        for version in ['v0.5.0','v0.6.0']:
            older=root/'artifacts/validation'/version
            report=json.loads((older/'summary.json').read_text(encoding='utf8'))
            for name,digest in report['artifactSha256'].items():check('历史产物保持 '+version+'/'+name,sha(older/name)==digest)
        links=0
        for path in [root/'README.md',root/'CHANGELOG.md',*(root/'docs').glob('*.md')]:
            for target in re.findall(r'\]\(([^)]+)\)',path.read_text(encoding='utf8')):
                if target.startswith(('http:','https:','#','mailto:')):continue
                target=target.strip('<>').split('#')[0]
                check('文档链接 '+str(path.relative_to(root))+' -> '+target,(path.parent/target).exists());links+=1
        check('独立新场景原始及默认 STEP 全通过',len(s['independentFreeformVerification']['cases'])==14 and all(x['passed'] for x in s['independentFreeformVerification']['cases']))
        report=dict(passed=True,binarySha256=s['binarySha256'],sourceFiles=len(s['sourceSha256']),artifacts=len(s['artifactSha256']),documentLinks=links,checks=checks)
    except Exception as e:
        report=dict(passed=False,error=str(e),checks=checks)
        raise
    finally:
        (results/'release-audit.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf8')
    print(json.dumps({k:v for k,v in report.items() if k!='checks'},ensure_ascii=False))

if __name__=='__main__':main()
