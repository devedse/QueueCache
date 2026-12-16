#Requires -Version 7
# Stabilization R13: assemble the production package and its installer from the drivers Microsoft signed. CI runs
# it through build/Build-SignedRelease.ps1 with the set committed under signed-drivers/, and a publisher can run it
# by hand on Windows (docs/DEVELOPMENT.md, "Production packages and the publisher handoff"). It holds no key and
# signs, submits or publishes nothing; it copies the returned files unchanged.
#
# The drivers keep the version they were submitted with. The applications can come from a later build, so a
# release does not need a new signing for every change, but only while the driver sources are exactly those of the
# submission (Assert-DriverSources): the package records both versions, and setup checks the drivers against theirs.
#
# It refuses, before it writes a package, unless:
# - the submission CAB is the one its manifest (build/Build-DriverPackages.ps1) names: Release, Distribution
#   drivers, eight files, each with its SHA-256;
# - the returned drivers are exactly that submission, signed: per driver its SYS, INF and CAT (and at most its
#   PDB, unchanged) and nothing else; the INF unchanged; the SYS the submitted binary with an embedded signature
#   added (same Authenticode digest), the same Distribution variant and version, matching the submitted PDB;
# - the applications come from an unsigned Release package CI built from a clean tree, as its SHA256SUMS.txt lists
#   them (its Lab drivers are not used); this checkout is clean and at that package's commit; that commit is the
#   submission's or a later one with the same driver sources;
# - the result passes build/Test-PackageLayout.ps1 (Distribution, production, license notices) and the
#   installer's own production checks (packaging/Install-Driver.ps1: Microsoft's driver signatures, valid
#   without test signing on this PC, and catalogs listing each SYS and INF).
# Output in artifacts/production/<run>: the package folder and ZIP, QueueCache-<version>-setup.exe and the build
# record QueueCache-<version>-x64-production.json (commit, inputs, signers, toolchain, SHA-256 of every file).
[CmdletBinding()]
param(
    # The unsigned submission CAB from CI (artifact QueueCache-attestation-<version>-unsigned); its manifest
    # (.json) beside it.
    [Parameter(Mandatory)][string]$SubmissionCab,
    # The signed drivers Partner Center returned, extracted: a qcachelab and a qcramdisk folder.
    [Parameter(Mandatory)][string]$SignedDrivers,
    # An unsigned Release package from CI (artifact QueueCache-x64-Release-<version>-unsigned) of the submission's
    # commit or a later one: its ZIP or the folder it extracts to. Only its applications are used.
    [Parameter(Mandatory)][string]$ApplicationPackage,
    [string]$Compiler
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
. "$PSScriptRoot/SetupChecks.ps1"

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

# The extracted CAB holds exactly the files the manifest lists, as it lists them.
function Assert-SubmittedFiles([string]$Directory, $Manifest)
{
    $base = (Resolve-Path -LiteralPath $Directory).Path
    $files = @(Get-ChildItem -LiteralPath $base -File -Recurse -Force)
    if ($files.Count -ne @($Manifest.files).Count)
    {
        throw "The submission CAB holds $($files.Count) files; its manifest lists $(@($Manifest.files).Count)."
    }
    foreach ($entry in $Manifest.files)
    {
        $path = Join-Path $base $entry.path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.sha256)
        {
            throw "The submission CAB's $($entry.path) is not the file its manifest records."
        }
    }
}

# What Partner Center returned must be the submission, signed. Microsoft embeds its signature in each SYS and
# replaces each catalog with its own (checked afterwards with the installer's production checks); anything else
# must be as submitted.
function Assert-ReturnedDrivers([string]$Returned, [string]$Submitted)
{
    $top = @(Get-ChildItem -LiteralPath $Returned -Force | ForEach-Object { if ($_.PSIsContainer) { "$($_.Name)/" } else { $_.Name } } | Sort-Object)
    if (($top -join ',') -ine 'qcachelab/,qcramdisk/')
    {
        throw "The signed drivers must be the folders qcachelab and qcramdisk and nothing else; found: $($top -join ', ')."
    }
    foreach ($name in 'qcachelab', 'qcramdisk')
    {
        $folder = Join-Path $Returned $name
        $present = @(Get-ChildItem -LiteralPath $folder -Force | ForEach-Object { if ($_.PSIsContainer) { "$($_.Name)/" } else { $_.Name } })
        foreach ($required in 'sys', 'inf', 'cat')
        {
            if ($present -notcontains "$name.$required")
            {
                throw "The signed drivers have no $name/$name.$required."
            }
        }
        $unexpected = @($present | Where-Object { $_ -notin @("$name.sys", "$name.inf", "$name.cat", "$name.pdb") })
        if ($unexpected.Count)
        {
            throw "Unexpected file in the signed $name driver: $($unexpected -join ', '). Find out why it is there before packaging."
        }
        foreach ($unchanged in @("$name.inf", "$name.pdb"))
        {
            $path = Join-Path $folder $unchanged
            if ((Test-Path -LiteralPath $path) -and
                (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath (Join-Path $Submitted "$name/$unchanged") -Algorithm SHA256).Hash)
            {
                throw "The signed $name driver's $unchanged differs from the submitted one."
            }
        }
        Assert-SignedImage -Submitted (Join-Path $Submitted "$name/$name.sys") -Signed (Join-Path $folder "$name.sys")
    }
}

# The applications come from an unsigned Release package CI built from a clean tree; every application file must be
# the one its SHA256SUMS.txt lists. Returns its build-info.json. Its commit and the submission's are compared by
# Assert-DriverSources.
function Assert-ApplicationPackage([string]$Directory)
{
    $path = Join-Path $Directory 'build-info.json'
    if (-not (Test-Path -LiteralPath $path -PathType Leaf))
    {
        throw "The application package has no build-info.json: $Directory"
    }
    $metadata = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ("$($metadata.version)" -notmatch '^\d+\.\d+\.\d+\.\d+$' -or "$($metadata.commit)" -notmatch '^[0-9a-f]{40}$' -or
        $metadata.configuration -cne 'Release' -or $metadata.variant -cne 'Lab' -or $metadata.signing -cne 'unsigned' -or $metadata.workingTreeDirty -ne $false)
    {
        throw ("The application package is not an unsigned Release package CI built from a clean tree: it records version " +
            "$($metadata.version), commit $($metadata.commit), $($metadata.configuration), variant $($metadata.variant), " +
            "signing $($metadata.signing), working tree dirty: $($metadata.workingTreeDirty).")
    }
    $sums = Join-Path $Directory 'SHA256SUMS.txt'
    if (-not (Test-Path -LiteralPath $sums -PathType Leaf))
    {
        throw 'The application package has no SHA256SUMS.txt.'
    }
    $listed = @{}
    foreach ($line in Get-Content -LiteralPath $sums)
    {
        $parts = $line -split '  ', 2
        if ($parts.Count -ne 2 -or $parts[0] -notmatch '^[0-9A-Fa-f]{64}$')
        {
            throw "Invalid line in the application package's SHA256SUMS.txt: $line"
        }
        $listed[$parts[1].Replace('\', '/')] = $parts[0]
    }
    foreach ($folder in 'controller', 'desktop')
    {
        $files = @(Get-ChildItem -LiteralPath (Join-Path $Directory $folder) -File -Recurse -Force -ErrorAction SilentlyContinue)
        if (-not $files.Count)
        {
            throw "The application package has no $folder folder."
        }
        foreach ($file in $files)
        {
            $relative = [IO.Path]::GetRelativePath($Directory, $file.FullName).Replace('\', '/')
            if (-not $listed.ContainsKey($relative) -or $listed[$relative] -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)
            {
                throw "Application file $relative is not the one the package's SHA256SUMS.txt lists."
            }
        }
        foreach ($relative in @($listed.Keys | Where-Object { $_ -like "$folder/*" }))
        {
            if (-not (Test-Path -LiteralPath (Join-Path $Directory $relative) -PathType Leaf))
            {
                throw "Application file $relative is missing from the package."
            }
        }
    }
    foreach ($component in 'controller/qcache.exe', 'controller/QueueCache.Developer.dll', 'desktop/QueueCache.Desktop.exe')
    {
        if (-not (Test-Path -LiteralPath (Join-Path $Directory $component) -PathType Leaf))
        {
            throw "The application package has no $component."
        }
    }
    return $metadata
}

# The signed drivers are reused only while the sources that decide them are unchanged since the commit CI built the
# submission from: the two drivers, the code they share and how their submission package is made and stamped.
# driver/powerlab is Lab-only and never submitted. The application commit must descend from the submitted one.
function Assert-DriverSources([string]$Repository, [string]$Submitted, [string]$Head)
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
    if ($changed.Count)
    {
        throw ("The driver sources changed after the signed drivers were built from $Submitted ($($changed -join ', ')). " +
            "Have this build's driver package (Actions artifact or release asset QueueCache-<version>-x64-attestation-unsigned.cab) signed instead.")
    }
}

# build-info.json of the production package: the trust path setup takes from it, and where it came from.
function New-ProductionMetadata($Manifest, $Application)
{
    return [ordered]@{ version = $Application.version; configuration = 'Release'; variant = 'Distribution'; signing = 'production'
        architecture = 'x64'; commit = $Application.commit; workingTreeDirty = $false; driverIncluded = $true; driverSigned = $true
        # The drivers' own version and the commit CI built them from (setup's Get-PackageDriverVersion).
        driverVersion = $Manifest.version; driverCommit = $Manifest.commit
        storageCorrectnessValidated = $false; dotnetSdk = $Application.dotnetSdk; wdkSdkPackage = $Application.wdkSdkPackage
        # Do not infer native build or analysis results from the Lab applications,
        # a successful INF check or the presence of a submission CAB.
        driverBuild = [ordered]@{ msbuildVersion = $Manifest.driverBuild.msbuildVersion
            compiler = $Manifest.driverBuild.compiler; compilerVersion = $Manifest.driverBuild.compilerVersion
            compilerResult = $Manifest.driverBuild.compilerResult ?? 'notRecorded'
            staticAnalysisResult = $Manifest.driverBuild.staticAnalysisResult ?? 'notRecorded'
            wdkKit = $Manifest.wdkKit; infVerifH = $Manifest.infVerifH ?? 'notRecorded' }
        submissionCab = $Manifest.cab; submissionCabSha256 = $Manifest.cabSha256; createdUtc = [DateTime]::UtcNow.ToString('O')
    }
}

# The package: the applications, each driver's returned SYS, INF and CAT unchanged with its submitted PDB, and
# the same documents and notices as the lab package (build/Build.ps1), from this source tree.
function New-ProductionStage([string]$Stage, [string]$Application, [string]$Returned, [string]$Submitted, [string]$Source, $Metadata)
{
    New-Item -ItemType Directory -Path $Stage | Out-Null
    Copy-Item -LiteralPath (Join-Path $Application 'controller'), (Join-Path $Application 'desktop') -Destination $Stage -Recurse
    foreach ($driver in @(@('driver', 'qcachelab'), @('ramdisk', 'qcramdisk')))
    {
        $folder = (New-Item -ItemType Directory -Path (Join-Path $Stage $driver[0])).FullName
        foreach ($extension in 'sys', 'inf', 'cat')
        {
            Copy-Item -LiteralPath (Join-Path $Returned "$($driver[1])/$($driver[1]).$extension") -Destination (Join-Path $folder "$($driver[1]).$extension")
        }
        Copy-Item -LiteralPath (Join-Path $Submitted "$($driver[1])/$($driver[1]).pdb") -Destination (Join-Path $folder "$($driver[1]).pdb")
    }
    Copy-Item -LiteralPath (Join-Path $Source 'LICENSE'), (Join-Path $Source 'THIRD_PARTY_NOTICES.md'), (Join-Path $Source 'README.md') -Destination $Stage
    Copy-Item -LiteralPath (Join-Path $Source 'LICENSES') -Destination (Join-Path $Stage 'LICENSES') -Recurse
    $docs = (New-Item -ItemType Directory -Path (Join-Path $Stage 'docs')).FullName
    foreach ($document in 'KNOWN_ISSUES.md', 'LICENSING_REVIEW.md', 'CACHE_POLICIES.md')
    {
        Copy-Item -LiteralPath (Join-Path $Source "docs/$document") -Destination $docs
    }
    $Metadata | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Stage 'build-info.json') -Encoding utf8
}

# Every file below a folder with its SHA-256, in the CAB manifest's form.
function Get-FileRecords([string]$Directory)
{
    $base = (Resolve-Path -LiteralPath $Directory).Path
    return @(Get-ChildItem -LiteralPath $base -File -Recurse -Force | Sort-Object FullName | ForEach-Object {
            [ordered]@{ path = [IO.Path]::GetRelativePath($base, $_.FullName).Replace('\', '/'); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
        })
}

$cab = (Resolve-Path -LiteralPath $SubmissionCab).Path
$manifest = Read-SubmissionManifest $cab
$driverVersion = $manifest.version
if (-not $Compiler)
{
    $Compiler = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
}
if (-not (Test-Path -LiteralPath $Compiler))
{
    throw 'Install Inno Setup 6 or specify -Compiler.'
}
$returned = (Resolve-Path -LiteralPath $SignedDrivers).Path
$id = [guid]::NewGuid().ToString('N')
$work = Join-Path $root "artifacts/production/work-$id"
New-Item -ItemType Directory -Path $work -Force | Out-Null
try
{
    # The applications first: this checkout must be at their commit, and that commit decides whether the signed
    # drivers still fit.
    $application = (Resolve-Path -LiteralPath $ApplicationPackage).Path
    if (Test-Path -LiteralPath $application -PathType Leaf)
    {
        $expanded = Join-Path $work 'application'
        Expand-Archive -LiteralPath $application -DestinationPath $expanded
        # The Actions artifact ZIP holds the package ZIP.
        $inner = @(Get-ChildItem -LiteralPath $expanded -Force)
        if ($inner.Count -eq 1 -and $inner[0].Extension -eq '.zip' -and -not (Test-Path -LiteralPath (Join-Path $expanded 'build-info.json')))
        {
            $expanded = Join-Path $work 'application-package'
            Expand-Archive -LiteralPath $inner[0].FullName -DestinationPath $expanded
        }
        $application = $expanded
    }
    $applicationMetadata = Assert-ApplicationPackage $application
    $version = $applicationMetadata.version
    $head = & git -C $root rev-parse HEAD
    if ($LASTEXITCODE)
    {
        throw 'Cannot determine the source commit.'
    }
    $changes = & git -C $root status --porcelain --untracked-files=no
    if ($head -cne $applicationMetadata.commit -or $changes)
    {
        throw "Run this from a clean checkout of the application package's commit $($applicationMetadata.commit); this tree is at $head$(if ($changes) { ' with changes' })."
    }
    Assert-DriverSources $root $manifest.commit $head
    Write-Host "Applications $version ($head); drivers $driverVersion ($($manifest.commit)), driver sources unchanged."
    $run = Join-Path $root "artifacts/production/QueueCache-$version-production-$id"
    New-Item -ItemType Directory -Path $run -Force | Out-Null

    # The submission as CI built it. Windows' tar reads cabinets; expand.exe is the fallback. Either way the
    # result must be exactly the manifest's eight files.
    $submitted = (New-Item -ItemType Directory -Path (Join-Path $work 'submitted')).FullName
    $extracted = $false
    try
    {
        & tar.exe -xf $cab -C $submitted
        $extracted = -not $LASTEXITCODE -and @(Get-ChildItem -LiteralPath $submitted -File -Recurse).Count
    }
    catch
    {
        Write-Host "tar.exe could not extract $($cab): $_"
    }
    if (-not $extracted)
    {
        Remove-Item -LiteralPath $submitted -Recurse -Force
        $submitted = (New-Item -ItemType Directory -Path (Join-Path $work 'submitted')).FullName
        & expand.exe '-F:*' $cab $submitted
        if ($LASTEXITCODE) { throw "Cannot extract $cab ($LASTEXITCODE)." }
    }
    Assert-SubmittedFiles $submitted $manifest
    Write-Host "Submission verified: $($manifest.cab) ($($manifest.cabSha256)), commit $($manifest.commit)."

    Assert-ReturnedDrivers $returned $submitted
    foreach ($name in 'qcachelab', 'qcramdisk')
    {
        $driver = Join-Path $returned "$name/$name.sys"
        & "$PSScriptRoot/Test-DriverSymbols.ps1" -Driver $driver -Symbols (Join-Path $submitted "$name/$name.pdb")
        & "$PSScriptRoot/Test-DriverVariant.ps1" -Variant Distribution -Driver $driver
        $info = (Get-Item -LiteralPath $driver).VersionInfo
        if ($info.FileVersion -cne $driverVersion -or $info.ProductVersion -cne $driverVersion)
        {
            throw "The signed $name driver is version $($info.FileVersion), not the submitted $driverVersion."
        }
    }
    Write-Host 'Returned drivers verified: the submitted binaries with an embedded signature, INF and symbols unchanged.'

    $name = "QueueCache-$version-x64-production"
    $stage = Join-Path $run $name
    $metadata = New-ProductionMetadata $manifest $applicationMetadata
    New-ProductionStage $stage $application $returned $submitted $root $metadata
    & "$PSScriptRoot/Test-PackageLayout.ps1" -PackageDirectory $stage -Variant Distribution
    # The installer's own checks, on this PC: the package as setup will see it.
    Assert-PackageDrivers $stage (Get-Content -LiteralPath (Join-Path $stage 'build-info.json') -Raw | ConvertFrom-Json)
    $signatures = @(Assert-ProductionDrivers $stage)
    Write-Host 'Production checks passed: Microsoft driver signatures valid on this PC without test signing; catalogs list each driver and INF.'
    Get-ChildItem $stage -File -Recurse | Where-Object Name -ne 'SHA256SUMS.txt' | Sort-Object FullName | ForEach-Object {
        '{0}  {1}' -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash, [IO.Path]::GetRelativePath($stage, $_.FullName)
    } | Set-Content (Join-Path $stage 'SHA256SUMS.txt') -Encoding utf8
    $archive = "$stage.zip"
    Compress-Archive -Path "$stage/*" -DestinationPath $archive
    & "$PSScriptRoot/Build-Installer.ps1" -SignedPackageDirectory $stage -Compiler $Compiler -OutputDirectory $run
    $installer = Join-Path $run "QueueCache-$version-setup.exe"
    if (-not (Test-Path -LiteralPath $installer -PathType Leaf))
    {
        throw "The installer compiler did not write $installer."
    }
    $applicationArchive = if (Test-Path -LiteralPath $ApplicationPackage -PathType Leaf) { Get-Item -LiteralPath $ApplicationPackage } else { $null }
    # The build record for the maintainers' archive, in the submission manifest's form.
    [ordered]@{ package = Split-Path $archive -Leaf; packageSha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
        installer = Split-Path $installer -Leaf; installerSha256 = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash
        variant = 'Distribution'; signing = 'production'; version = $version; configuration = 'Release'; architecture = 'x64'
        commit = $head; driverVersion = $driverVersion; driverCommit = $manifest.commit
        submission = [ordered]@{ cab = $manifest.cab; cabSha256 = $manifest.cabSha256; files = @($manifest.files) }
        returned = @(Get-FileRecords $returned)
        driverBuild = $metadata.driverBuild
        signatures = @($signatures)
        application = [ordered]@{ package = $(if ($applicationArchive) { $applicationArchive.Name } else { Split-Path $ApplicationPackage -Leaf })
            sha256 = $(if ($applicationArchive) { (Get-FileHash -LiteralPath $applicationArchive.FullName -Algorithm SHA256).Hash } else { $null })
            dotnetSdk = $applicationMetadata.dotnetSdk; wdkSdkPackage = $applicationMetadata.wdkSdkPackage }
        toolchain = [ordered]@{ innoSetup = (Get-Item -LiteralPath $Compiler).VersionInfo.ProductVersion; powershell = $PSVersionTable.PSVersion.ToString()
            windows = [Environment]::OSVersion.VersionString }
        files = @(Get-FileRecords $stage)
        createdUtc = [DateTime]::UtcNow.ToString('O')
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $run "QueueCache-$version-x64-production.json") -Encoding utf8
    Write-Host "Production package: $archive"
    Write-Host "Installer: $installer"
    Write-Host "Build record: $(Join-Path $run "QueueCache-$version-x64-production.json")"
    Write-Host 'Nothing was signed, submitted or published. Test this installer as docs/DEVELOPMENT.md describes before publishing it.'
}
finally
{
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
