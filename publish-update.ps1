param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [string]$Notes = "Solanify update"
)

$ErrorActionPreference = "Stop"
$cleanVer = $Version.TrimStart('v', 'V')
$tag = "v$cleanVer"

Write-Host "Bumping Solanify to $tag..." -ForegroundColor Magenta

$csproj = Join-Path $PSScriptRoot "Solanify.csproj"
$xml = Get-Content $csproj -Raw
if ($xml -match "<Version>.*?</Version>") {
    $xml = $xml -replace "<Version>.*?</Version>", "<Version>$cleanVer</Version>"
} else {
    $xml = $xml -replace "</RootNamespace>", "</RootNamespace>`r`n    <Version>$cleanVer</Version>"
}
Set-Content -Path $csproj -Value $xml -NoNewline

Write-Host "Building Release to verify..." -ForegroundColor Cyan
dotnet build $csproj -c Release --no-incremental

Write-Host "Committing & pushing $tag to GitHub..." -ForegroundColor Cyan
Push-Location $PSScriptRoot
try {
    git add -A
    git commit -m "Release $tag - $Notes"
    git push origin main
    git tag -a $tag -m "$Notes"
    git push origin $tag
    Write-Host ""
    Write-Host "Done! GitHub Actions is now building Solanify $tag." -ForegroundColor Green
    Write-Host "Once the action finishes (~1-2 min), your friend's Solanify app will automatically prompt her to update!" -ForegroundColor Green
}
finally {
    Pop-Location
}
