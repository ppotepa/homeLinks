# Configure the native OpenCode service for Windows Docker Desktop.
$ErrorActionPreference = 'Stop'
$installer = Join-Path $PSScriptRoot 'install-opencode-host.py'
if (Get-Command py -ErrorAction SilentlyContinue) {
    & py -3 $installer @args
} elseif (Get-Command python -ErrorAction SilentlyContinue) {
    & python $installer @args
} else {
    Write-Error 'Python 3 is required. Install it from https://www.python.org/downloads/windows/ and run this script again.'
    exit 1
}
exit $LASTEXITCODE
