"""发布审计：绑定当前二进制、源码、实机证据、历史文件和文档链接。"""
import argparse,hashlib,json,re
from pathlib import Path

def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()

def main():
    p=argparse.ArgumentParser();p.add_argument('--results',type=Path,required=True);p.add_argument('--history-root',type=Path,help='可选历史验证归档目录，包含 v0.5.0 与 v0.6.0')
    args=p.parse_args()
    root=Path(__file__).resolve().parent.parent;results=args.results.resolve();s=json.loads((results/'summary.json').read_text(encoding='utf8'));checks=[]
    def check(name,passed,details=None):
        checks.append(dict(name=name,passed=bool(passed),details=details))
        if not passed:raise AssertionError(name)
    try:
        check('全部准入条件满足',s['fullAcceptancePassed'])
        schema=json.loads((root/'docs/tool-schema.json').read_text(encoding='utf8'))['tools']
        tools={t['name'] for t in schema}
        suites=json.loads((root/'scripts/suites.json').read_text(encoding='utf8'))
        check('工具完整且唯一',len(tools)==len(schema)==s['directSuccessfulToolCount']==s['discoveredToolCount']
              and sorted(tools)==sorted(s['directSuccessfulTools']))
        check('全部套件与版本清单一致',sorted(x['suite'] for x in s['suites'])==sorted(suites) and len(set(suites))==len(suites))
        check('目标版本匹配',s['target']==json.loads((root/'artifacts/server/sw-target.json').read_text(encoding='utf-8-sig')))
        check('版本清单已绑定',{'docs/tool-schema.json','scripts/suites.json'}<=s['sourceSha256'].keys())
        for entry in s['suites']:
            name=entry['suite']+'/result.json'
            check('套件证据 '+name,entry['functionalSuccess'] and entry['binarySha256']==s['binarySha256']
                  and s['artifactSha256'][name]==entry['sha256'])
        check('发布二进制匹配',sha(root/'artifacts/server/SolidworksMcp.dll')==s['binarySha256'])
        skill = root/'skills/solidworks'
        version=re.search(r'^  version: "([0-9]+\.[0-9]+\.[0-9]+)"$',(skill/'SKILL.md').read_text(encoding='utf8'),re.M)
        deps=json.loads((root/'artifacts/server/SolidworksMcp.deps.json').read_text(encoding='utf8'))
        check('验收、发布构建与 Skill 版本一致',version and s['version']==version[1] and 'SolidworksMcp/'+s['version'] in deps['libraries'])
        paths = {p.relative_to(root).as_posix() for p in skill.rglob('*') if p.is_file() and p.suffix in ('.md','.yaml','.ps1')}
        check('安装脚本哈希绑定',sha(skill/'scripts/setup.ps1') in (root/'scripts/install-remote.ps1').read_text(encoding='utf8').lower())
        check('Skill 文件清单与验证记录一致', 'skills/solidworks/SKILL.md' in paths and
              paths == {p for p in s['sourceSha256'] if p.startswith('skills/solidworks/')})
        for name,digest in s['sourceSha256'].items():check('源码 '+name,sha(root/name)==digest)
        for name,digest in s['artifactSha256'].items():check('实测产物 '+name,sha(results/name)==digest)
        for version in (['v0.5.0','v0.6.0'] if args.history_root else []):
            older=args.history_root/version
            report=json.loads((older/'summary.json').read_text(encoding='utf8'))
            for name,digest in report['artifactSha256'].items():check('历史产物保持 '+version+'/'+name,sha(older/name)==digest)
        links=0
        for path in [root/'README.md',root/'CHANGELOG.md',*(root/'docs').glob('*.md'),*skill.rglob('*.md')]:
            for target in re.findall(r'\]\(([^)]+)\)',path.read_text(encoding='utf8')):
                if target.startswith(('http:','https:','#','mailto:')):continue
                target=target.strip('<>').split('#')[0]
                check('文档链接 '+str(path.relative_to(root))+' -> '+target,(path.parent/target).exists());links+=1
        check('独立新场景原始及默认 STEP 全通过',len(s['independentFreeformVerification']['cases'])==14 and all(x['passed'] for x in s['independentFreeformVerification']['cases']))
        report=dict(passed=True,historyChecked=bool(args.history_root),binarySha256=s['binarySha256'],sourceFiles=len(s['sourceSha256']),artifacts=len(s['artifactSha256']),documentLinks=links,checks=checks)
    except Exception as e:
        report=dict(passed=False,error=str(e),checks=checks)
        raise
    finally:
        (results/'release-audit.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf8')
    print(json.dumps({k:v for k,v in report.items() if k!='checks'},ensure_ascii=False))

if __name__=='__main__':main()
