param(
    [switch]$PlanOnly,
    [ValidateRange(1, 3)][int]$KeepArchives = 3
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'MVoxel\MVoxel.csproj'
$build = Join-Path $repo '构建'
$latest = Join-Path $build '最新版'
$archiveDir = Join-Path $build '绿色版'
$stage = Join-Path $build '.stage'
$bundle = Join-Path $stage 'MVoxel'
$package = Join-Path $bundle 'Runtime'
$props = [xml][IO.File]::ReadAllText((Join-Path $repo 'Directory.Build.props'))
$version = [string]$props.Project.PropertyGroup.Version
$versionPattern = '(?:0|[1-9][0-9]{0,4})(?:\.(?:0|[1-9][0-9]{0,4})){2}'
if ($version -notmatch "^$versionPattern$" -or ($version.Split('.') | Where-Object { [int]$_ -gt 65534 })) {
    throw "Version 必须为 X.X.X，每段取值 0 到 65534。"
}
$archive = Join-Path $archiveDir "MVoxel-v$version-win-x64.zip"
$archiveTemporary = Join-Path $stage 'MVoxel-portable.zip'

if ($PlanOnly) {
    Write-Host "计划执行："
    Write-Host "  发布：dotnet publish $project -c Release -r win-x64 --self-contained true -o $package"
    Write-Host "  启动：$latest\MVoxel.exe"
    Write-Host "  压缩包：$archive（保留最近 $KeepArchives 个）"
    return
}

# 只关闭本仓库的 Release 编辑器，不影响其他位置的绿色版。
$release = Join-Path $repo 'MVoxel\bin\Release'
foreach ($process in Get-Process -Name MVoxel -ErrorAction SilentlyContinue) {
    if ($process.Path -eq "$latest\MVoxel.exe" -or $process.Path -like "$release\*\MVoxel.exe") {
        Stop-Process -InputObject $process -Force
        $process.WaitForExit()
    }
}

New-Item -ItemType Directory -Path $archiveDir -Force | Out-Null
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
try {
    # 同步更新 Rider 和旧快捷方式直接启动的框架依赖版。
    & dotnet build $project --configuration Release -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE." }
    # 自包含发布：包内自带 .NET 运行时，用户解压后不用另装 .NET
    New-Item -ItemType Directory -Path $stage | Out-Null
    & dotnet publish $project --configuration Release --runtime win-x64 --self-contained true `
        -p:NuGetAudit=false -p:NoWarn=NU1900 `
        -p:DebugType=None -p:DebugSymbols=false -p:MVoxelPortableHost=true --output $package
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
    # MCP 客户端与编辑器共用自包含运行时，单独发布后只合并 CLI 的入口文件。
    $cliPublish = Join-Path $stage 'cli'
    & dotnet publish (Join-Path $repo 'MVoxel.Cli\MVoxel.Cli.csproj') -c Release -r win-x64 --self-contained true `
        -p:NuGetAudit=false -p:DebugType=None -p:DebugSymbols=false -p:MVoxelPortableHost=true --output $cliPublish
    if ($LASTEXITCODE -ne 0) { throw "MCP publish failed with exit code $LASTEXITCODE." }
    foreach ($extension in @('portable.exe', 'dll', 'runtimeconfig.json', 'deps.json')) {
        Copy-Item -LiteralPath (Join-Path $cliPublish "MVoxel.Cli.$extension") -Destination $package -ErrorAction Stop
    }
    foreach ($appName in @('MVoxel', 'MVoxel.Cli')) {
        Move-Item -LiteralPath (Join-Path $package "$appName.portable.exe") -Destination (Join-Path $bundle "$appName.exe")
    }
    Remove-Item -LiteralPath (Join-Path $package 'MVoxel.exe')
    $exe = Join-Path $bundle 'MVoxel.exe'
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion -ne $version) {
        throw "发布程序的产品版本与 $version 不一致。"
    }
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
        throw "Self-contained publish output missing MVoxel.exe: $package"
    }
    foreach ($native in @('cimgui.dll', 'glfw3.dll', 'shaderc_shared.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $package $native) -PathType Leaf)) {
            throw "Self-contained publish output missing native dependency: $native"
        }
    }
    # 自包含发布会把原生库平铺到根目录，.NET 宿主按 deps.json 能直接加载；
    # 但 Silk.NET 的加载器按 runtimes/<rid>/native 探测，这里再放一份兼容副本
    $nativeDir = Join-Path $package 'runtimes\win-x64\native'
    New-Item -ItemType Directory -Path $nativeDir -Force | Out-Null
    foreach ($native in @('cimgui.dll', 'glfw3.dll', 'shaderc_shared.dll')) {
        Copy-Item -LiteralPath (Join-Path $package $native) -Destination (Join-Path $nativeDir $native)
    }
    foreach ($content in @('Editor\Fonts', 'Editor\Guide\Docs', 'Editor\Icons', 'Editor\Brand', 'Plugins')) {
        if (-not (Test-Path -LiteralPath (Join-Path $package $content) -PathType Container)) {
            throw "Self-contained publish output missing content directory: $content"
        }
    }
    # 固定 OIDN 及设备模块版本。缓存只放在被忽略的构建目录，每次使用均核对上游摘要。
    & (Join-Path $repo 'tools\package-oidn.ps1') -Destination (Join-Path $package 'OIDN')
    $license = Join-Path $package 'Editor\Rendering\LICENSE.Bytesized.txt'
    if (-not (Test-Path -LiteralPath $license -PathType Leaf)) {
        throw "Self-contained publish output missing rendering license: $license"
    }
    # 开源许可与第三方声明是分发合规的硬要求，任何一份缺失都中止打包
    $requiredLicenses = @(
        'LICENSE',
        'THIRD-PARTY-NOTICES.md',
        'Licenses\MIT.txt',
        'Licenses\MIT-FluentUI.txt',
        'Licenses\Apache-2.0.txt',
        'Licenses\BSD-2-Clause.txt',
        'Licenses\BSD-3-Clause.txt',
        'Licenses\zlib.txt'
    )
    foreach ($relative in $requiredLicenses) {
        if (-not (Test-Path -LiteralPath (Join-Path $package $relative) -PathType Leaf)) {
            throw "Self-contained publish output missing license file: $relative"
        }
    }
    Get-ChildItem -LiteralPath $package -Recurse -File -Filter '*.pdb' | Remove-Item -Force
    # 在发布机编译与设备无关的 SPIR-V。驱动管线缓存仍由各台电脑自行建立。
    $shaderError = Join-Path $stage 'shader-build.log'
    $shaderBuild = Start-Process -FilePath $exe -ArgumentList '--package-shaders' -WindowStyle Hidden -Wait -PassThru -RedirectStandardError $shaderError
    if ($shaderBuild.ExitCode -ne 0 -or @(Get-ChildItem -LiteralPath (Join-Path $package 'Shaders') -Filter '*.spv' -File).Count -ne 10) {
        throw "Failed to precompile the Vulkan scene shaders ($($shaderBuild.ExitCode)): $(Get-Content -LiteralPath $shaderError -Raw)"
    }
    foreach ($destination in @("$release\net10.0-windows", "$release\net10.0-windows\win-x64")) {
        Copy-Item -LiteralPath (Join-Path $package 'Shaders') -Destination $destination -Recurse -Force
    }
    # 开发版按 AppContext.BaseDirectory 加载 OIDN。仅更新已生成的编辑器和 CLI 目录。
    $cliRelease = Join-Path $repo 'MVoxel.Cli\bin\Release'
    foreach ($destination in @("$release\net10.0-windows", "$release\net10.0-windows\win-x64",
                                "$cliRelease\net10.0-windows", "$cliRelease\net10.0-windows\win-x64")) {
        if (Test-Path -LiteralPath $destination -PathType Container) {
            Copy-Item -LiteralPath (Join-Path $package 'OIDN') -Destination $destination -Recurse -Force
        }
    }
    $readme = @"
MVoxel v$version Windows x64 绿色版

请先解压整个文件夹，再双击 MVoxel.exe；请保留文件夹内的全部文件，不要只单独拖出 exe。
Runtime 存放运行库、着色器、字体和内置资源，不要拆开。程序自带 .NET 运行时。
运行需要支持 Vulkan 的显卡和驱动，驱动过旧时请先更新显卡驱动。
Runtime/OIDN 包含 CPU、CUDA、HIP 和 SYCL 降噪组件。显卡降噪需要兼容的硬件及驱动。
请解压到有写入权限的目录。配置、插件、缓存、日志、恢复数据和离线任务状态保存在程序旁的 MVoxelData，默认新建工程位于旁边的 Projects。升级或移动前备份这两个目录和另存的项目。日志位于 MVoxelData/Logs。关闭程序后可清理 MVoxelData/Cache 和 Temp，不要删除 Recovery 或 Config。旧版本的用户数据不会自动删除或合并。
"@
    [IO.File]::WriteAllText((Join-Path $bundle '使用说明.txt'), ($readme -replace "`n", "`r`n"),
        [Text.UTF8Encoding]::new($false))
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($bundle, $archiveTemporary, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    # 确认压缩包可打开且启动文件完整，再更新最新版并轮换旧包。
    $zip = [System.IO.Compression.ZipFile]::OpenRead($archiveTemporary)
    try {
        $entry = $zip.GetEntry('MVoxel.exe')
        if (@($zip.Entries | Where-Object { $_.FullName -match '^MVoxelData[\\/]' }).Count) {
            throw 'Portable ZIP must not contain runtime data.'
        }
        if (!$entry -or $entry.Length -ne (Get-Item -LiteralPath $exe).Length) {
            throw 'Portable ZIP has a missing or incomplete MVoxel.exe.'
        }
    } finally {
        $zip.Dispose()
    }
    # 只从干净的发布目录压缩，避免把用户的便携数据带入 ZIP。更新时保留用户额外文件。
    New-Item -ItemType Directory -Path $latest -Force | Out-Null
    Get-ChildItem -LiteralPath $bundle -Force | Copy-Item -Destination $latest -Recurse -Force
    Write-Host "直接启动：$latest\MVoxel.exe"
    if (Test-Path -LiteralPath $archive -PathType Leaf) {
        [IO.File]::Replace($archiveTemporary, $archive, (Join-Path $stage 'previous.zip'))
    } else {
        Move-Item -LiteralPath $archiveTemporary -Destination $archive -ErrorAction Stop
    }
    $packageMb = (Get-ChildItem -LiteralPath $package -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
    Write-Host ("发布输出 {0:N1} MB，已打包为：{1}" -f $packageMb, $archive)
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}

# 三段版本按数字比较，旧时间戳包排在版本包后。
$files = Get-ChildItem -LiteralPath $archiveDir -File
$archives = @($files | Where-Object { $_.Name -match "^MVoxel-v$versionPattern-win-x64\.zip$" } |
    Sort-Object { [version]($_.BaseName -replace '^MVoxel-v|-win-x64$', '') } -Descending)
$archives += @($files |
    Where-Object { $_.Name -match '^MVoxel-portable-[0-9]{8}-[0-9]{6}\.zip$' } |
    Sort-Object Name -Descending)
# 始终保留本次生成的包。
$expired = @($archives | Where-Object { $_.FullName -ne $archive } | Select-Object -Skip ($KeepArchives - 1))
foreach ($old in $expired) {
    Write-Host "删除较旧的便携包：$($old.Name)"
    Remove-Item -LiteralPath $old.FullName -Force
}
Write-Host ("绿色版整理完成，保留 {0} 个，删除 {1} 个。" -f ($archives.Count - $expired.Count), $expired.Count)
