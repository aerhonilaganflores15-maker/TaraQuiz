param($Verbose = $false)

$errorActionPreference = 'SilentlyContinue'

Write-Host "Building TaraQuiz project..." -ForegroundColor Cyan

$dotnet = "C:\Program Files\dotnet\dotnet.exe"
$project = Join-Path -Path "D:\Quiz Maker AI\TaraQuiz\TaraQuiz" -ChildPath "TaraQuiz.csproj"

if (-not (Test-Path $project)) {
    Write-Error "Project file not found: $project"
    exit 1
}

$arguments = @()
if ($Verbose) {
    $arguments += "--verbosity detailed"
}

try {
    $process = Start-Process -FilePath $dotnet -ArgumentList "build $project $arguments" -RedirectStandardOutput -RedirectStandardError -Wait -PassThru
    $output = $process.StandardOutput.ReadToEnd()
    $errors = $process.StandardError.ReadToEnd()

    if ($process.ExitCode -eq 0) {
        Write-Host "Build SUCCESSFUL" -ForegroundColor Green
        if ($output) { Write-Host $output }
        if ($errors) { Write-Host "Warnings: $errors" -ForegroundColor Yellow }
    }
    else {
        Write-Host "Build FAILED" -ForegroundColor Red
        if ($errors) { Write-Host $errors }
        exit 1
    }
}
catch {
    Write-Error "Failed to execute dotnet build: $_"
    exit 1
}