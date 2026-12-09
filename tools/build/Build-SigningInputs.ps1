[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $Dotnet = 'dotnet',
    [switch] $UseRestoredDependencies
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
if ([IO.Path]::GetPathRoot($output) -ine [IO.Path]::GetPathRoot($repo) -or
    (Test-Path -LiteralPath $output)) {
    throw 'Select a fresh signing output directory on the checkout drive.'
}

function Invoke-Checked([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($File)) failed with exit code $LASTEXITCODE." }
}

$tools = Join-Path (Get-Item 'Env:ProgramFiles(x86)').Value 'Microsoft Visual Studio/Installer/vswhere.exe'
$msbuild = Invoke-Checked $tools @('-latest','-products','*','-version','[18.0,19.0)',
    '-requires','Microsoft.Component.MSBuild','-find','MSBuild\Current\Bin\amd64\MSBuild.exe') |
    Select-Object -First 1
if (!$msbuild -or !(Test-Path -LiteralPath $msbuild -PathType Leaf)) { throw 'Visual Studio 2026 x64 MSBuild is required.' }
$makeAppx = Join-Path (Get-Item 'Env:ProgramFiles(x86)').Value 'Windows Kits/10/bin/10.0.26100.0/x64/makeappx.exe'
if (!(Test-Path -LiteralPath $makeAppx -PathType Leaf)) { throw 'Windows SDK 10.0.26100.0 MakeAppx is required.' }
$python = (Get-Command python.exe).Source
$pwsh = (Get-Command pwsh.exe).Source

Push-Location -LiteralPath $repo
try {
    $setup = @()
    if (!$UseRestoredDependencies) {
        $work = Join-Path $repo 'work'
        $environment = Join-Path $work 'build-venv'
        Invoke-Checked $python @('-m','venv',$environment)
        $venvPython = Join-Path $environment 'Scripts/python.exe'
        Invoke-Checked $venvPython @('-m','pip','install','conan==2.29.1')
        $conan = Join-Path $environment 'Scripts/conan.exe'
        $env:CONAN_HOME = Join-Path $work 'conan'

        # The existing recovery tool verifies the complete archive against the pinned Git tag.
        $reference = 'kuba-zip/0.3.2#ba1b74a465ed339e1a309840b21d7f36'
        Invoke-Checked $conan @('download',$reference,'--only-recipe','--remote','conancenter')
        $recipe = (Invoke-Checked $conan @('cache','path',$reference) | Select-Object -Last 1).Trim()
        $dependency = Join-Path $work 'kuba-tag-v0.3.2.git'
        $archive = Join-Path $work 'kuba-tag-v0.3.2.tar.gz'
        $verifiedRecipe = Join-Path $work 'conan-recipe-kuba-zip-verified'
        $cache = Join-Path $work 'conan-sources'
        Invoke-Checked 'git.exe' @('clone','--bare','--depth','1','--branch','v0.3.2',
            'https://github.com/kuba--/zip.git',$dependency)
        Invoke-WebRequest -Uri 'https://codeload.github.com/kuba--/zip/tar.gz/refs/tags/v0.3.2' -OutFile $archive -TimeoutSec 60
        Invoke-Checked $python @('-B','tools/build/prepare-kuba-zip.py','--tag-repo',$dependency,
            '--archive',$archive,'--recipe',$recipe,'--output',$verifiedRecipe,'--download-cache',$cache)
        $conanConfig = Join-Path $env:CONAN_HOME 'global.conf'
        Add-Content -LiteralPath $conanConfig -Value ([Environment]::NewLine + "core.sources:download_cache=$($cache.Replace('\','/'))") -Encoding utf8
        Invoke-Checked $conan @('export',$verifiedRecipe,'--version','0.3.2')
        $setup = @('--restore-dependencies')
    }

    foreach ($variant in 'standalone','the-order') {
        $directory = Join-Path $output ("archives/$variant")
        $identity = Join-Path $output ("identities/$variant/VnUpscaler.Identity.msix")
        $flavor = @()
        if ($variant -eq 'the-order') { $flavor += '--the-order-plugin' }
        Invoke-Checked $python (@('-B','tools/build/package_native.py','--out',$directory,
            '--pwsh',$pwsh,'--dotnet',$Dotnet,'--msbuild',$msbuild) + $setup + $flavor)
        $setup = @()
        Invoke-Checked $python @('-B','tools/build/package_identity.py','--release',$directory,
            '--output',$identity,'--makeappx',$makeAppx)
    }
} finally { Pop-Location }
