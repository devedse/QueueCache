#Requires -Version 5.1
# Exercise the installer's Windows calls (declared in memory, without compiling C#) on one
# temporary file. Never run the installer or open a volume.
$ErrorActionPreference = 'Stop'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    "$PSScriptRoot/../packaging/Install-Driver.ps1", [ref]$tokens, [ref]$errors)
if ($errors.Count)
{
    throw ($errors | Out-String)
}
# Add-Type compiles with csc.exe through temporary files, which failed in the installer's context on
# one PC (0.4.924.1, "A required privilege is not held by the client").
if ($ast.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Add-Type' }, $true).Count)
{
    throw 'Install-Driver.ps1 must not use Add-Type; declare Windows calls in New-SetupNative.'
}
$definitions = @($ast.FindAll({ param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in @('New-SetupNative', 'TestSigningActive', 'FlushVolume')
        }, $false))
if ($definitions.Count -ne 3)
{
    throw 'Expected the installer''s native declarations, test-signing check and volume flush.'
}
foreach ($definition in $definitions)
{
    . ([scriptblock]::Create($definition.Extent.Text))
}
$setupNative = New-SetupNative

# Read-only. Test signing is off on a CI runner and on in the lab; either way the query must succeed.
if ((TestSigningActive) -isnot [bool])
{
    throw 'TestSigningActive must return a Boolean.'
}

# A letter without a volume: the Unicode path must reach CreateFileW and its Windows error the exception.
$used = @([IO.DriveInfo]::GetDrives() | ForEach-Object { $_.Name.Substring(0, 1).ToUpperInvariant() })
$letter = @([char[]](68..90) | ForEach-Object { [string]$_ } | Where-Object { $used -notcontains $_ })[0]
$code = $null
try
{
    FlushVolume $letter
}
catch [ComponentModel.Win32Exception]
{
    $code = $_.Exception.NativeErrorCode
    if ($_.Exception.Message -ne "Cannot open volume $($letter): to flush it")
    {
        throw "Unexpected message: $($_.Exception.Message)"
    }
}
if ($code -notin @(2, 3))
{
    throw "Opening missing volume $($letter): should fail with Windows error 2 or 3, not '$code'."
}

# FlushFileBuffers and CloseHandle on a new temporary file that is deleted when its handle closes.
$path = Join-Path ([IO.Path]::GetTempPath()) ('QueueCache-SetupNative-' + [guid]::NewGuid().ToString('N') + '.tmp')
# GENERIC_WRITE | DELETE, no sharing, CREATE_NEW, FILE_FLAG_DELETE_ON_CLOSE.
$handle = $setupNative::CreateFileW($path, [uint32]1073807360, 0, [IntPtr]::Zero, 1, [uint32]67108864, [IntPtr]::Zero)
if ($handle -eq [IntPtr]::new(-1))
{
    throw "Cannot create $path (Windows error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))."
}
try
{
    if (-not $setupNative::FlushFileBuffers($handle))
    {
        throw "Cannot flush $path (Windows error $([Runtime.InteropServices.Marshal]::GetLastWin32Error()))."
    }
}
finally
{
    if (-not $setupNative::CloseHandle($handle))
    {
        throw 'CloseHandle failed.'
    }
}
if (Test-Path -LiteralPath $path)
{
    throw "$path was not deleted when its handle closed."
}
Write-Host "Setup native calls passed in PowerShell $($PSVersionTable.PSVersion) (test signing active: $(TestSigningActive))."
