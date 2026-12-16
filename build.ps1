param(
    [string]$IsccPath,
    [switch]$Candidate,
    [switch]$PreserveStaging
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath($PSScriptRoot)
$projectDir = Join-Path $repoRoot 'src\PortBridge'
$projectPath = Join-Path $projectDir 'PortBridge.csproj'
$distDir = [IO.Path]::GetFullPath((Join-Path $repoRoot 'dist'))
$stageDir = [IO.Path]::GetFullPath((Join-Path $distDir 'setup-staging'))
$publishDir = Join-Path $stageDir 'win-x64'
$setupScript = Join-Path $repoRoot 'installer\PortBridge.iss'

function Copy-PackageLicenses([string]$projectDir, [string]$licenseOutput) {
    # Include license texts from the exact NuGet packages used for this build.
    $assetsPath = Join-Path $projectDir 'obj\project.assets.json'
    if (!(Test-Path -LiteralPath $assetsPath)) { throw '发布后未找到 NuGet 项目依赖清单。' }
    $assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
    foreach ($library in $assets.libraries.PSObject.Properties) {
        if ($library.Value.type -ne 'package') { continue }
        foreach ($cache in $assets.packageFolders.PSObject.Properties.Name) {
            $packageDir = Join-Path $cache $library.Value.path
            if (!(Test-Path -LiteralPath $packageDir)) { continue }
            $packageFiles = Get-ChildItem -LiteralPath $packageDir -File | Where-Object { $_.Name -match '^(LICENSE|NOTICE|THIRD.PARTY)' }
            if ($packageFiles.Count -gt 0) {
                $packageName = $library.Name -replace '[/\\]', '-'
                $packageLicenseDir = Join-Path $licenseOutput $packageName
                New-Item -ItemType Directory -Path $packageLicenseDir -Force | Out-Null
                $packageFiles | Copy-Item -Destination $packageLicenseDir
            }
            break
        }
    }
}

$version = (Get-Content -LiteralPath (Join-Path $repoRoot 'release-version.txt') -Raw).Trim()
[xml]$projectXml = Get-Content -LiteralPath $projectPath -Raw
$projectVersion = [string]$projectXml.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $version -ne $projectVersion) {
    throw 'release-version.txt 必须与 PortBridge.csproj 的版本一致。'
}

$displayVersion = if ($Candidate) { "$version-Candidate" } else { $version }
$productVersion = $displayVersion.ToLowerInvariant()

if (!(Test-Path -LiteralPath $setupScript)) { throw "未找到安装脚本：$setupScript" }

Push-Location (Join-Path $repoRoot 'ui')
try {
    if ([version](node -p 'process.versions.node') -lt [version]'22.12.0') { throw '前端构建需要 Node.js 22.12 或更高版本。' }
    npm.cmd ci --prefer-offline --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) { throw '前端依赖还原失败。' }
    .\node_modules\.bin\vue-tsc.cmd --noEmit
    if ($LASTEXITCODE -ne 0) { throw '前端类型检查失败。' }
    .\node_modules\.bin\vite.cmd build
    if ($LASTEXITCODE -ne 0) { throw '前端构建失败。' }
}
finally { Pop-Location }

# Keep all staging operations inside the repository's fixed dist directory.
$distPrefix = $distDir.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
if (!$stageDir.StartsWith($distPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw "拒绝访问仓库 dist 目录之外的暂存路径：$stageDir"
}
if (Test-Path -LiteralPath $stageDir) {
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
try {
    New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

    dotnet publish $projectPath -c Release -r win-x64 --self-contained true "-p:Version=$productVersion" -p:IncludeSourceRevisionInInformationalVersion=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReferencesDocumentationFiles=false -p:DebugType=None -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw 'PortBridge Windows x64 发布失败。' }

    $appExe = Join-Path $publishDir 'PortBridge.exe'
    if (!(Test-Path -LiteralPath $appExe)) { throw '发布输出中未找到 PortBridge.exe。' }
    if ((Get-Item -LiteralPath $appExe).VersionInfo.ProductVersion -ne $productVersion) {
        throw '发布程序版本不匹配。'
    }
    foreach ($asset in 'ui\index.html','ui\licenses\web-dependencies.md','ui\fonts\inter-OFL.txt','ui\fonts\space-grotesk-OFL.txt') {
        if (!(Test-Path -LiteralPath (Join-Path $publishDir $asset))) { throw "未找到界面资源或许可证 $asset" }
    }
    Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination $publishDir
    Copy-Item -LiteralPath (Join-Path $repoRoot 'THIRD-PARTY-NOTICES.md') -Destination $publishDir

    $licenseOutput = Join-Path $publishDir 'licenses'
    New-Item -ItemType Directory -Path $licenseOutput -Force | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $repoRoot 'licenses') -File | Copy-Item -Destination $licenseOutput

    Copy-PackageLicenses $projectDir $licenseOutput

    # Publish each extension independently of the desktop installation directory.
    $listings = @()
    Push-Location $repoRoot
    try {
        foreach ($source in Get-ChildItem -Directory -LiteralPath (Join-Path $repoRoot 'extensions')) {
            $manifestPath = Join-Path $source.FullName 'extension.json'
            $manifest = [IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json
            if ($manifest.id -cne $source.Name -or $manifest.schemaVersion -ne 1 -or $manifest.version -notmatch '^\d+\.\d+\.\d+$') {
                throw "拓展清单无效 $manifestPath"
            }
            $bundle = Join-Path $stageDir "extensions\$($manifest.id)"
            $worker = Join-Path $source.FullName 'worker'
            $ui = Join-Path $source.FullName 'ui'
            .\ui\node_modules\.bin\vue-tsc.cmd --noEmit -p (Join-Path $ui 'tsconfig.json')
            if ($LASTEXITCODE -ne 0) { throw '拓展界面类型检查失败。' }
            .\ui\node_modules\.bin\vite.cmd build $ui
            if ($LASTEXITCODE -ne 0) { throw '拓展界面构建失败。' }
            dotnet publish $worker -c Release -r win-x64 --self-contained true "-p:Version=$($manifest.version)" -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeSourceRevisionInInformationalVersion=false -p:DebugType=None -o (Join-Path $bundle 'worker')
            if ($LASTEXITCODE -ne 0) { throw '拓展程序发布失败。' }
            Copy-Item -LiteralPath (Join-Path $ui 'dist') -Recurse -Destination (Join-Path $bundle 'ui')
            if (!(Test-Path -LiteralPath (Join-Path $bundle $manifest.entry)) -or !(Test-Path -LiteralPath (Join-Path $bundle 'ui\index.html'))) {
                throw '拓展程序或界面入口缺失。'
            }
            Copy-Item -LiteralPath $manifestPath, (Join-Path $repoRoot 'LICENSE') -Destination $bundle
            $licenses = Join-Path $bundle 'licenses'
            New-Item -ItemType Directory -Path $licenses -Force | Out-Null
            Get-ChildItem -LiteralPath (Join-Path $repoRoot 'licenses') -Filter 'DOTNET-*' -File | Copy-Item -Destination $licenses
            if (Test-Path -LiteralPath (Join-Path $source.FullName 'licenses')) {
                Get-ChildItem -LiteralPath (Join-Path $source.FullName 'licenses') -File | Copy-Item -Destination $licenses
            }
            Copy-PackageLicenses $worker $licenses
            $file = "PortBridge-$($manifest.id)-$($manifest.version)-win-x64.zip"
            $zip = Join-Path $distDir $file
            if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
            [IO.Compression.ZipFile]::CreateFromDirectory($bundle, $zip)
            $listings += [ordered]@{ manifest = $manifest; asset = $file; size = (Get-Item $zip).Length; sha256 = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant() }
        }
    }
    finally { Pop-Location }
    $catalog = [ordered]@{ schemaVersion = 1; extensions = $listings } | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText((Join-Path $distDir 'PortBridge-extensions.json'), $catalog, [Text.UTF8Encoding]::new($false))

    if (!$IsccPath) { $IsccPath = $env:ISCC_PATH }
    $compilerCandidates = @()
    if ($IsccPath) { $compilerCandidates += $IsccPath }
    $localCompiler = Join-Path $repoRoot '..\工具\Inno Setup 7.1.1\ISCC.exe'
    if (Test-Path -LiteralPath $localCompiler) { $compilerCandidates += $localCompiler }
    if ($env:ProgramFiles) {
        $programFilesCompiler = Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe'
        if (Test-Path -LiteralPath $programFilesCompiler) { $compilerCandidates += $programFilesCompiler }
    }
    $pathCompiler = Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue
    if ($pathCompiler) { $compilerCandidates += $pathCompiler.Source }
    $compiler = $compilerCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (!$compiler) { throw '未找到 Inno Setup 7.1.1 编译器。请安装该版本，或通过 -IsccPath / ISCC_PATH 指定 ISCC.exe。' }

    $compilerVersion = (& $compiler --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $compilerVersion -ne '7.1.1') {
        throw "安装包固定使用 Inno Setup 7.1.1；当前编译器报告版本：$compilerVersion"
    }

    $outputName = "PortBridge-$displayVersion-Setup-x64"
    Push-Location $repoRoot
    try {
        & $compiler "--define=AppVersion=$displayVersion" "--define=NumericVersion=$version" "--output-dir=$distDir" "--output-filename=$outputName" $setupScript
        if ($LASTEXITCODE -ne 0) { throw 'Inno Setup 安装包编译失败。' }
    }
    finally {
        Pop-Location
    }

    $setupOutput = Join-Path $distDir "$outputName.exe"
    if (!(Test-Path -LiteralPath $setupOutput)) { throw 'Inno Setup 未生成预期的 Setup 文件。' }
    $setupHash = Get-FileHash -LiteralPath $setupOutput -Algorithm SHA256
    Write-Host "已生成：$setupOutput"
    Write-Host "SHA-256：$($setupHash.Hash)"
}
finally {
    if (!$PreserveStaging -and (Test-Path -LiteralPath $stageDir)) {
        Remove-Item -LiteralPath $stageDir -Recurse -Force
    }
}
