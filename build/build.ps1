param(
    [string]$Configuration = "Release",
    [switch]$FrameworkDependent,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$rootDir = (Resolve-Path (Join-Path $scriptDir "..")).Path
$outDir = Join-Path $scriptDir "release"

Write-Host "================================================================="
Write-Host "      Building SpaceGuard ($Configuration)      "
Write-Host "================================================================="
Write-Host "Project Root: $rootDir"
Write-Host "Output Dir:   $outDir"
Write-Host ""

# 1. Run Tests
if (-not $SkipTests) {
    Write-Host "[1/3] Running Unit Test Suite..."
    $testProject = Join-Path $rootDir "tests\SpaceGuard.Tests\SpaceGuard.Tests.csproj"
    dotnet test $testProject -c $Configuration --verbosity normal
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Unit tests failed! Build aborted."
        exit $LASTEXITCODE
    }
    Write-Host "All unit tests passed successfully!"
    Write-Host ""
} else {
    Write-Host "[1/3] Skipping tests."
}

# 2. Build Solution
Write-Host "[2/3] Compiling Solution..."
$slnPath = Join-Path $rootDir "SpaceGuard.slnx"
dotnet build $slnPath -c $Configuration
if ($LASTEXITCODE -ne 0) {
    Write-Error "Compilation failed! Build aborted."
    exit $LASTEXITCODE
}
Write-Host "Solution built successfully!"
Write-Host ""

# 3. Publish Release Executable
Write-Host "[3/3] Publishing Release Application..."
$uiProject = Join-Path $rootDir "src\SpaceGuard.UI\SpaceGuard.UI.csproj"

if (Test-Path $outDir) {
    Remove-Item $outDir -Recurse -Force
}

$publishArgs = @(
    "publish",
    $uiProject,
    "-c", $Configuration,
    "-r", "win-x64",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-o", $outDir
)

# Note: this SDK ignores "--self-contained" on the command line, so the
# property must be set explicitly. Self-contained is the default because the
# published EXE is meant to run on machines without .NET installed.
if ($FrameworkDependent) {
    $publishArgs += "-p:SelfContained=false"
} else {
    $publishArgs += "-p:SelfContained=true"
}

dotnet $publishArgs
if ($LASTEXITCODE -ne 0) {
    Write-Error "Publish failed! Build aborted."
    exit $LASTEXITCODE
}

Write-Host ""
Write-Host "================================================================="
Write-Host "                     BUILD COMPLETE!                             "
Write-Host "================================================================="
Write-Host "Published artifacts located in: $outDir"
Get-ChildItem -Path $outDir | Select-Object Name, Length, LastWriteTime | Format-Table -AutoSize
