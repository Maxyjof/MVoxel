param([Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference = 'Stop'
$cacheDir = Join-Path (Split-Path -Parent $PSScriptRoot) '构建\Dependencies'
$name = 'oidn-2.5.1.x64.windows'
$sha256 = 'f11f91bc072a5e3a564515724cb72ab8fcfbc445c84a84c197ff9b16cc01396f'
New-Item -ItemType Directory -Force -Path $cacheDir | Out-Null
$archive = Join-Path $cacheDir "$name.zip"
if (-not (Test-Path -LiteralPath $archive -PathType Leaf)) {
    $download = Join-Path $cacheDir ("$name-" + [guid]::NewGuid() + ".tmp")
    try {
        & curl.exe --fail --location --retry 3 --output $download "https://github.com/OpenImageDenoise/oidn/releases/download/v2.5.1/$name.zip"
        if ($LASTEXITCODE -ne 0) { throw 'Cannot download Intel Open Image Denoise.' }
        if ((Get-FileHash -LiteralPath $download).Hash -ne $sha256) { throw 'Invalid OIDN download.' }
        Move-Item -LiteralPath $download -Destination $archive
    } finally {
        if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
    }
}
if ((Get-FileHash -LiteralPath $archive).Hash -ne $sha256) { throw "OIDN checksum mismatch: $archive" }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($archive)
try {
    New-Item -ItemType Directory -Force -Path (Join-Path $Destination 'doc') | Out-Null
    foreach ($file in @('bin/OpenImageDenoise.dll', 'bin/OpenImageDenoise_core.dll',
        'bin/OpenImageDenoise_device_cpu.dll', 'bin/OpenImageDenoise_device_cuda.dll',
        'bin/OpenImageDenoise_device_hip.dll', 'bin/OpenImageDenoise_device_sycl.dll',
        'bin/tbb12.dll', 'bin/tbbbind.dll', 'bin/tbbbind_2_0.dll', 'bin/tbbbind_2_5.dll',
        'bin/sycl9.dll', 'bin/ur_loader.dll', 'bin/ur_win_proxy_loader.dll',
        'bin/ur_adapter_level_zero.dll', 'bin/ur_adapter_level_zero_v2.dll',
        'doc/LICENSE.txt', 'doc/third-party-programs.txt',
        'doc/third-party-programs-oneTBB.txt', 'doc/third-party-programs-DPCPP.txt')) {
        $entry = $zip.GetEntry("$name/$file")
        if (!$entry -or !$entry.Length) { throw "Missing OIDN file: $file" }
        $path = Join-Path $Destination ($file -replace '^bin/', '')
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $true)
    }
} finally { $zip.Dispose() }
