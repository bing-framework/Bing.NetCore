[CmdletBinding()]
param(
    [string]$ResultsDirectory = 'artifacts/validation/sql-isolation-contract',
    [switch]$RoutingOnly
)

[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$OutputEncoding = [Text.UTF8Encoding]::new($false)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$results = [IO.Path]::GetFullPath($ResultsDirectory, $root)
$caseRoot = Join-Path $results ('case-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $caseRoot -Force | Out-Null
$buildRoot = Join-Path $caseRoot 'build'
$props = Join-Path $root 'eng/sql-aot/isolated-output.props'

# 执行冒烟入口的真实辅助夹具调用段，用轻量替身记录两个参数。
$fakeRepository = Join-Path $caseRoot 'repository'
$fakeTests = Join-Path $fakeRepository 'eng/perf/tests'
New-Item -ItemType Directory -Path $fakeTests -Force | Out-Null
$fixtureStub = @'
param([string]$ResultsDirectory, [string]$WorkDirectory)
New-Item -ItemType Directory -Path $ResultsDirectory -Force | Out-Null
@{ results = $ResultsDirectory; work = $WorkDirectory } | ConvertTo-Json |
    Set-Content -LiteralPath (Join-Path $ResultsDirectory 'routing.json') -Encoding utf8
$global:LASTEXITCODE = 0
'@
foreach ($name in @('SqlCleanBuildPeak.Tests.ps1', 'BuildProcessTree.Tests.ps1')) {
    [IO.File]::WriteAllText((Join-Path $fakeTests $name), $fixtureStub, [Text.UTF8Encoding]::new($false))
}
$smokeSource = [IO.File]::ReadAllText((Join-Path $root 'eng/ci/tests/Invoke-SqlBenchmarkSmoke.Tests.ps1'), [Text.Encoding]::UTF8)
$start = $smokeSource.IndexOf('    $snapshotOutput =', [StringComparison]::Ordinal)
$end = $smokeSource.IndexOf('    $result.status = "PASS"', [StringComparison]::Ordinal)
if ($start -lt 0 -or $end -le $start) { throw '无法定位冒烟入口的辅助夹具调用段。' }
$repositoryRoot = $fakeRepository
$directory = Join-Path $caseRoot 'reports'
New-Item -ItemType Directory -Path $directory -Force | Out-Null
$result = [ordered]@{ steps = @() }
& ([scriptblock]::Create($smokeSource.Substring($start, $end - $start)))
$expected = @(@{ name = 'VerifyCleanBuildSnapshot'; report = 'clean-build'; work = 'clean-build' })
if ($IsWindows) { $expected += @{ name = 'VerifyBuildProcessTree'; report = 'process-tree'; work = 'process-tree' } }
$errors = @()
foreach ($item in $expected) {
    $step = @($result.steps | Where-Object name -EQ $item.name)
    $report = Join-Path $directory $item.report
    $capture = Join-Path $report 'routing.json'
    if ($step.Count -ne 1 -or !(Test-Path -LiteralPath $capture)) {
        $errors += "$($item.name) 未成功调用。"
        continue
    }
    $arguments = Get-Content -LiteralPath $capture -Raw -Encoding utf8 | ConvertFrom-Json
    if ($arguments.results -ne $report -or $arguments.work -ne (Join-Path $buildRoot $item.work) -or $step[0].results -ne $report) {
        $errors += "$($item.name) 必须把报告和临时夹具分别路由到报告目录与验证构建目录。"
    }
}
if ($errors.Count) { throw ($errors -join ' ') }
Write-Output 'PASS 冒烟辅助夹具调用分别路由报告与验证构建目录'
if ($RoutingOnly) { return }

# 冒烟入口在模拟编译失败后会写收据；只检查正式入口传给 dotnet 的构建合同。
$shim = Join-Path $caseRoot 'run-smoke.ps1'
$shimText = @'
param([string]$Runner, [string]$Reports, [string]$Build)
function global:dotnet { $global:LASTEXITCODE = 9; 'expected simulated build failure' }
& $Runner -ResultsDirectory $Reports -BuildDirectory $Build
'@
[IO.File]::WriteAllText($shim, $shimText, [Text.UTF8Encoding]::new($false))
$smokeReports = Join-Path $caseRoot 'smoke'
& (Get-Command pwsh).Source -NoProfile -File $shim -Runner (Join-Path $root 'eng/ci/tests/Invoke-SqlBenchmarkSmoke.Tests.ps1') -Reports $smokeReports -Build $buildRoot | Out-Null
$receipts = @(Get-ChildItem -LiteralPath $smokeReports -Recurse -File -Filter 'result.json' -ErrorAction SilentlyContinue)
if ($receipts.Count -ne 1) { throw '模拟失败应产生一份基准冒烟收据。' }
$receipt = Get-Content -LiteralPath $receipts[0].FullName -Raw -Encoding utf8 | ConvertFrom-Json
$command = @($receipt.steps[0].command)
$index = [Array]::IndexOf($command, '--artifacts-path')
if ($receipt.status -ne 'FAIL' -or $receipt.steps[0].exitCode -ne 9 -or $index -lt 0 -or $command[$index + 1] -ne (Join-Path $buildRoot 'benchmark') -or
    ('-p:CustomBeforeMicrosoftCommonTargets=' + $props) -notin $command) {
    throw '基准冒烟入口必须隔离整个构建引用图与 XML 文档。'
}
Write-Output 'PASS 基准冒烟入口传入隔离构建参数'

# 用真实 MSBuild 求值不同工程与目标框架，验证公共属性被覆盖后的实际路径。
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$cases = @(
    @{ project = 'framework/tests/Bing.Data.Sql.Tests/Bing.Data.Sql.Tests.csproj'; framework = 'net6.0'; runtime = '' }
    @{ project = 'framework/tests/Bing.Data.Sql.Tests/Bing.Data.Sql.Tests.csproj'; framework = 'net8.0'; runtime = '' }
    @{ project = 'framework/tests/Bing.Data.Sql.Benchmarks/Bing.Data.Sql.Benchmarks.csproj'; framework = 'net8.0'; runtime = '' }
    @{ project = 'framework/src/Bing.Data.Sql/Bing.Data.Sql.csproj'; framework = 'net8.0'; runtime = 'win-x64' }
)
$seenDocs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$seenObj = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$prefix = [IO.Path]::GetFullPath($buildRoot).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
foreach ($case in $cases) {
    $arguments = @('msbuild', (Join-Path $root $case.project), '-nologo',
        '-getProperty:OutputPath,OutDir,TargetPath,DocumentationFile,IntermediateOutputPath,MSBuildProjectExtensionsPath,CompilerGeneratedFilesOutputPath',
        '-p:Configuration=Release', '-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$buildRoot",
        "-p:TargetFramework=$($case.framework)", "-p:RuntimeIdentifier=$($case.runtime)",
        '-p:EmitCompilerGeneratedFiles=true', "-p:CustomBeforeMicrosoftCommonTargets=$props")
    $json = & $dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "MSBuild 属性求值失败：$($case.project) $($case.framework)" }
    $properties = ($json | Out-String | ConvertFrom-Json).Properties
    foreach ($name in @('OutputPath', 'OutDir', 'TargetPath', 'DocumentationFile', 'IntermediateOutputPath',
        'MSBuildProjectExtensionsPath', 'CompilerGeneratedFilesOutputPath')) {
        $value = [IO.Path]::GetFullPath([string]$properties.$name, $root)
        if (!$value.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "$($case.project) $($case.framework) 的 $name 未隔离：$value"
        }
    }
    if (!$seenDocs.Add([IO.Path]::GetFullPath($properties.DocumentationFile, $root)) -or
        !$seenObj.Add([IO.Path]::GetFullPath($properties.IntermediateOutputPath, $root))) {
        throw '不同工程或目标框架共用了 XML 文档或中间目录。'
    }
}
Write-Output 'PASS 四个真实 MSBuild 工程/目标框架的 XML、bin、obj 与生成源码均隔离'
