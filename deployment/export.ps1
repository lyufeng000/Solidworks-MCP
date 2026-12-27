#requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet('private-runtime','framework-dependent')][string]$Mode='private-runtime',
    [string]$DotnetRoot,
    [string]$BundleVersion,
    [string]$ServerDirectory,
    [string]$ServerVersion,
    [int]$ExpectedToolCount=0,
    [switch]$VerifyStage1Baseline
)
. (Join-Path $PSScriptRoot 'common.ps1')
Assert-Platform
$projectRoot=Split-Path -Parent $PSScriptRoot
$output=[IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw "输出目录必须不存在，拒绝覆盖：$output" }
if (!$ServerDirectory) { $ServerDirectory=Join-Path $projectRoot 'artifacts\server' }
$serverDllPath=Join-Path $ServerDirectory 'SolidworksMcp.dll'
$skillEntry=Get-Content -Raw -LiteralPath (Join-Path $projectRoot 'skills\solidworks\SKILL.md')
if ($skillEntry -notmatch '(?m)^  version: "(\d+\.\d+\.\d+)"\r?$') { throw 'Skill 缺少版本号。' }
if (!$BundleVersion) { $BundleVersion=$Matches[1] }
if ($BundleVersion -ne $Matches[1]) { throw 'BundleVersion 与 Skill 版本不一致。' }
if (-not (Test-Path -LiteralPath $serverDllPath -PathType Leaf)) { throw "缺少服务端产物，请先运行 scripts\build.ps1：$serverDllPath" }
$binaryVersion=[Reflection.AssemblyName]::GetAssemblyName($serverDllPath).Version.ToString(3)
if (!$ServerVersion) { $ServerVersion=$binaryVersion }
if ($ServerVersion -ne $binaryVersion -or $BundleVersion -ne $binaryVersion) {
    throw "服务端 DLL ($binaryVersion)、ServerVersion ($ServerVersion) 与 Skill / BundleVersion ($BundleVersion) 必须一致。"
}
$serverDllSha256=Get-Sha256 $serverDllPath
$toolNames=@((Get-Content -Raw -LiteralPath (Join-Path $projectRoot 'docs\tool-schema.json') | ConvertFrom-Json).tools.name | Sort-Object)
if (!$ExpectedToolCount) { $ExpectedToolCount=$toolNames.Count }
if ($ExpectedToolCount -ne $toolNames.Count) { throw '工具清单与预期数量不匹配。' }
$buildTarget=Get-Content -Raw -LiteralPath (Join-Path $ServerDirectory 'sw-target.json') | ConvertFrom-Json
$stage1ManifestPath=Join-Path $PSScriptRoot 'stage1-manifest.json'
$stage1SummarySha256=$null
if (Test-Path -LiteralPath $stage1ManifestPath -PathType Leaf) {
    $baseline=Get-Content -LiteralPath $stage1ManifestPath -Raw | ConvertFrom-Json -AsHashtable
    $stage1SummarySha256=$baseline.summarySha256
    if ($VerifyStage1Baseline) {
        foreach ($entry in $baseline.files.GetEnumerator()) {
            $path=Join-Path $projectRoot $entry.Key
            if (-not (Test-Path -LiteralPath $path) -or (Get-Sha256 $path) -ne $entry.Value) { throw "第一阶段基线已变化，停止分发：$($entry.Key)" }
        }
    }
} elseif ($VerifyStage1Baseline) {
    throw "缺少第一阶段基线清单：$stage1ManifestPath"
}
if ($Mode -eq 'private-runtime') {
    if (-not $DotnetRoot) { $DotnetRoot=Split-Path -Parent (Get-Command dotnet -ErrorAction Stop).Source }
    $DotnetRoot=(Resolve-Path -LiteralPath $DotnetRoot).ProviderPath
    Assert-X64Exe (Join-Path $DotnetRoot 'dotnet.exe')
    $versions=@(Get-ChildItem -LiteralPath (Join-Path $DotnetRoot 'shared\Microsoft.WindowsDesktop.App') -Directory |
        Where-Object { $_.Name -match '^10\.0\.\d+$' -and (Test-Path -LiteralPath (Join-Path $DotnetRoot "shared\Microsoft.NETCore.App\$($_.Name)")) -and (Test-Path -LiteralPath (Join-Path $DotnetRoot "host\fxr\$($_.Name)")) } |
        Sort-Object { [version]$_.Name } -Descending)
    if (-not $versions.Count) { throw '缺少版本一致的 .NET 10 x64 NETCore、WindowsDesktop 和 host/fxr。' }
    $runtimeVersion=$versions[0].Name
}
$assets=Get-Content -LiteralPath (Join-Path $projectRoot 'src\SolidworksMcp\obj\project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
$cache=($assets.packageFolders.Keys | Select-Object -First 1)
if (-not (Test-Path -LiteralPath $cache)) { throw '分发机缺少构建时的 NuGet 缓存，无法收集依赖来源与声明。' }
[void][IO.Directory]::CreateDirectory($output)
foreach ($name in @('server','bin','skills','deployment','docs','licenses')) { [void][IO.Directory]::CreateDirectory((Join-Path $output $name)) }
Get-ChildItem -LiteralPath $ServerDirectory -File |
    Where-Object { $_.Extension -in '.dll','.json' -and $_.Name -notlike 'SolidWorks.Interop.*' } |
    Copy-Item -Destination (Join-Path $output 'server')

# Compile/reuse static native sw.exe launcher and include skills/solidworks + PS5.1/7 installers
$launcherScript=Join-Path $projectRoot 'scripts\build-launcher.ps1'
$launcherExe=Join-Path $projectRoot 'artifacts\launcher\sw.exe'
if (Test-Path -LiteralPath $launcherScript -PathType Leaf) {
    $null = & $launcherScript -OutputPath $launcherExe
    if (((Test-Path variable:LASTEXITCODE) -and $LASTEXITCODE -ne 0) -or -not (Test-Path -LiteralPath $launcherExe -PathType Leaf)) {
        throw "构建原生 sw.exe 启动器失败：$launcherExe"
    }
    Copy-Item -LiteralPath $launcherExe -Destination (Join-Path $output 'bin\sw.exe') -Force
}
$sourceSkillDir=Join-Path $projectRoot 'skills\solidworks'
if (Test-Path -LiteralPath (Join-Path $sourceSkillDir 'SKILL.md') -PathType Leaf) {
    $destSkillDir=Join-Path $output 'skills\solidworks'
    [void][IO.Directory]::CreateDirectory($destSkillDir)
    Copy-Item -Path (Join-Path $sourceSkillDir '*') -Destination $destSkillDir -Recurse -Force
}
foreach ($pair in @(
    @('bundle-install.ps1','install.ps1'),
    @('bundle-install.cmd','install.cmd'),
    @('bundle-uninstall.ps1','uninstall.ps1'),
    @('bundle-uninstall.cmd','uninstall.cmd')
)) {
    $tplPath=Join-Path $PSScriptRoot $pair[0]
    if (Test-Path -LiteralPath $tplPath -PathType Leaf) {
        Copy-Item -LiteralPath $tplPath -Destination (Join-Path $output $pair[1]) -Force
    }
}
foreach ($name in @('common.ps1','configure.ps1','doctor.ps1','probe.ps1','stage1-manifest.json')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination (Join-Path $output 'deployment')
}
Copy-Item -LiteralPath (Join-Path $projectRoot 'AGENT_DEPLOYMENT.md') -Destination $output
Copy-Item -LiteralPath (Join-Path $projectRoot 'LICENSE') -Destination $output
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'BUNDLE-README.md') -Destination (Join-Path $output 'README.md')
Get-ChildItem -LiteralPath (Join-Path $projectRoot 'docs') -File | Where-Object { $_.Extension -eq '.md' -or $_.Name -eq 'tool-schema.json' } | Copy-Item -Destination (Join-Path $output 'docs')
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'licenses\Apache-2.0.txt'),(Join-Path $PSScriptRoot 'licenses\Microsoft-MIT.txt'),(Join-Path $PSScriptRoot 'licenses\ModelContextProtocol-LICENSE.txt') -Destination (Join-Path $output 'licenses')
$packages=[Collections.Generic.List[object]]::new()
foreach ($entry in $assets.libraries.GetEnumerator()) {
    if ($entry.Value.type -ne 'package') { continue }
    $packageDir=Join-Path $cache $entry.Value.path
    $nuspec=Get-ChildItem -LiteralPath $packageDir -Filter '*.nuspec' | Select-Object -First 1
    [xml]$xml=Get-Content -LiteralPath $nuspec.FullName -Raw
    $meta=$xml.package.metadata
    $identity=$entry.Key.Replace('/','-')
    $licenseDir=Join-Path $output "licenses\packages\$identity"
    [void][IO.Directory]::CreateDirectory($licenseDir)
    Copy-Item -LiteralPath $nuspec.FullName -Destination $licenseDir
    Get-ChildItem -LiteralPath $packageDir -File | Where-Object { $_.Name -match '(?i)license|notice' } | Copy-Item -Destination $licenseDir
    $packages.Add(@{name=[string]$meta.id;version=[string]$meta.version;license=[string]$meta.license.InnerText;copyright=[string]$meta.copyright;source=[string]$meta.repository.url;commit=[string]$meta.repository.commit})
}
if ($Mode -eq 'private-runtime') {
    $runtimeDir=Join-Path $output 'runtime'
    [void][IO.Directory]::CreateDirectory($runtimeDir)
    foreach ($name in @('dotnet.exe','LICENSE.txt','ThirdPartyNotices.txt')) { Copy-Item -LiteralPath (Join-Path $DotnetRoot $name) -Destination $runtimeDir }
    foreach ($name in @('host\fxr','shared\Microsoft.NETCore.App','shared\Microsoft.WindowsDesktop.App')) {
        $target=Join-Path $runtimeDir $name
        [void][IO.Directory]::CreateDirectory($target)
        Copy-Item -LiteralPath (Join-Path $DotnetRoot "$name\$runtimeVersion") -Destination $target -Recurse
    }
}
$packages.ToArray() | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $output 'licenses\dependencies.json') -Encoding utf8NoBOM
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD-PARTY.md') -Destination (Join-Path $output 'licenses\README.md')
# 独立分发不携带数 GB 的历史模型/日志；不存在的源码证据链接转换成明确的来源说明。
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $output 'docs') -Filter '*.md') {
    $base=$file.DirectoryName
    $body=[IO.File]::ReadAllText($file.FullName)
    $body=[regex]::Replace($body,'!?\[([^\]]*)\]\(([^)]+)\)',{
        param($m)
        $target=$m.Groups[2].Value
        if ($target -match '^(https?:|#|mailto:)') { return $m.Value }
        $target=$target.Trim('<','>').Split('#')[0]
        if (Test-Path -LiteralPath (Join-Path $base $target)) { return $m.Value }
        return "$($m.Groups[1].Value)（完整源码项目中的 ``$target``；本分发目录未附该原始文件）"
    })
    [IO.File]::WriteAllText($file.FullName,$body,[Text.UTF8Encoding]::new($false))
}
$files=[ordered]@{}
foreach ($file in Get-ChildItem -LiteralPath $output -File -Recurse | Sort-Object FullName) {
    $files[[IO.Path]::GetRelativePath($output,$file.FullName).Replace('\','/')]=Get-Sha256 $file.FullName
}
$manifest=[ordered]@{formatVersion=1;targetYear=$buildTarget.year;toolNames=$toolNames;bundleVersion=$BundleVersion;serverVersion=$ServerVersion;expectedToolCount=$ExpectedToolCount;mode=$Mode;platform='win-x64';includesCliLauncher=(Test-Path -LiteralPath (Join-Path $output 'bin\sw.exe') -PathType Leaf);includesSkill=(Test-Path -LiteralPath (Join-Path $output 'skills\solidworks\SKILL.md') -PathType Leaf);binarySha256=$serverDllSha256;stage1SummarySha256=$stage1SummarySha256;runtimeVersion=$(if ($Mode -eq 'private-runtime') {$runtimeVersion} else {$null});builtAt=[DateTimeOffset]::Now.ToString('o');files=$files}
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $output 'distribution-manifest.json') -Encoding utf8NoBOM
$size=(Get-ChildItem -LiteralPath $output -File -Recurse | Measure-Object Length -Sum).Sum
@{outputDirectory=$output;bundleVersion=$manifest.bundleVersion;mode=$Mode;files=$files.Count;bytes=$size;manifestSha256=(Get-Sha256 (Join-Path $output 'distribution-manifest.json'));binarySha256=$manifest.binarySha256} | ConvertTo-Json -Compress
