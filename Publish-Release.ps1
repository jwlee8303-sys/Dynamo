$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
$projectPath = Join-Path $projectRoot 'Dynamo.csproj'
[xml]$project = Get-Content -LiteralPath $projectPath -Raw
$version = @($project.Project.PropertyGroup.Version | Where-Object { $_ })[0]
if (!$version) { throw 'Dynamo.csproj must define Version.' }

& dotnet publish $projectPath -c Release -p:PublishProfile=WindowsX64
if ($LASTEXITCODE -ne 0) { throw 'Release publish failed. Review the build output above.' }

$outputDirectory = Join-Path $projectRoot "publish\DynaMate-$version-win-x64"
$executablePath = Join-Path $outputDirectory 'DynaMate.exe'
if (!(Test-Path -LiteralPath $executablePath -PathType Leaf)) { throw "Published EXE missing: $executablePath" }
$extraFiles = @(Get-ChildItem -LiteralPath $outputDirectory -Recurse -File | Where-Object { $_.FullName -ne $executablePath })
if ($extraFiles.Count -gt 0) {
    throw ('Publish folder has additional files; inspect them before distribution. Existing files were preserved: ' + ($extraFiles.FullName -join ', '))
}
$executable = Get-Item -LiteralPath $executablePath
[pscustomobject]@{
    Executable = $executable.FullName
    Version = $executable.VersionInfo.ProductVersion
    Bytes = $executable.Length
    SHA256 = (Get-FileHash -LiteralPath $executablePath -Algorithm SHA256).Hash
    FilesToCopy = 'DynaMate.exe'
} | Format-List
