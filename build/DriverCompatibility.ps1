#Requires -Version 7
# Shared by the signed release preflight and final package assembly. No publication or network calls.

# The submission CAB and its manifest, as build/Build-DriverPackages.ps1 wrote them and build/Test-DriverCab.ps1
# checked them in CI.
function Read-SubmissionManifest([string]$Cab)
{
    $file = Get-Item -LiteralPath $Cab
    $path = [IO.Path]::ChangeExtension($file.FullName, '.json')
    if (-not (Test-Path -LiteralPath $path))
    {
        throw "Missing submission manifest $path"
    }
    $manifest = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($manifest.variant -cne 'Distribution' -or $manifest.configuration -cne 'Release' -or
        "$($manifest.version)" -notmatch '^\d+\.\d+\.\d+\.\d+$' -or "$($manifest.commit)" -notmatch '^[0-9a-f]{40}$')
    {
        throw "Submission manifest $path is not a Release submission of Distribution drivers with a version and commit."
    }
    if ($manifest.cab -cne $file.Name -or $manifest.cabSha256 -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)
    {
        throw "Submission manifest $path does not describe $($file.Name)."
    }
    $expected = @(foreach ($name in 'qcachelab', 'qcramdisk') { foreach ($extension in 'sys', 'pdb', 'inf', 'cat') { "$name/$name.$extension" } })
    $listed = @($manifest.files | Where-Object { "$($_.sha256)" -match '^[0-9A-Fa-f]{64}$' } | ForEach-Object { $_.path })
    if (@($manifest.files).Count -ne 8 -or (($listed | Sort-Object) -join ',') -cne (($expected | Sort-Object) -join ','))
    {
        throw "Submission manifest $path must list exactly the eight submitted files with their SHA-256."
    }
    return $manifest
}

# The signed drivers are reused only while the sources that decide them are unchanged since the commit CI built the
# submission from: the two drivers, the code they share and how their submission package is made and stamped.
# driver/powerlab is Lab-only and never submitted. The application commit must descend from the submitted one.
function Get-DriverSourceChanges([string]$Repository, [string]$Submitted, [string]$Head)
{
    $inputs = @('driver/qcache', 'driver/ramdisk', 'driver/shared', 'build/Build-DriverPackages.ps1', 'build/Drivers.ddf', 'build/packages.config')
    & git -C $Repository cat-file -e "$Submitted^{commit}" 2>$null
    if ($LASTEXITCODE)
    {
        throw "The signed drivers were built from $Submitted, which this checkout does not have. Fetch the full history (in CI: fetch-depth 0)."
    }
    if ($Submitted -ceq $Head)
    {
        return
    }
    & git -C $Repository merge-base --is-ancestor $Submitted $Head
    if ($LASTEXITCODE -eq 1)
    {
        throw "The signed drivers were built from $Submitted, which is not an ancestor of $Head."
    }
    if ($LASTEXITCODE)
    {
        throw "Cannot compare $Submitted with $Head (git merge-base exit $LASTEXITCODE)."
    }
    $changed = @(& git -C $Repository diff --name-only $Submitted $Head -- @inputs)
    if ($LASTEXITCODE)
    {
        throw "Cannot compare $Submitted with $Head (git diff exit $LASTEXITCODE)."
    }
    return $changed
}
