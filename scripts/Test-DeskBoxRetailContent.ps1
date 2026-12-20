# Exercise the release check with filenames only. No application, test
# assembly or installer is loaded or executed by this test.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$guard = Join-Path $PSScriptRoot 'Assert-DeskBoxRetailContent.ps1'
$valid = @(
    'DeskBox.exe', 'DeskBox.ThumbnailProxy.exe', 'DeskBox.UIAccess.exe',
    'DeskBox.Updater.exe', 'DeskBox.Shell.msix', 'deskbox_native.dll',
    'Assets/WebP-NOTICES.txt', 'zh-CN/Microsoft.ui.xaml.dll.mui',
    'assets/TestHostIcon.png', 'assets/DeskBox.TestsOverview.png'
)
& $guard -Paths $valid
$invalid = @(
    'DeskBox.Tests.dll', 'sub/obj/DESKBOX.TESTS.EXE', 'zh-CN\DeskBox.Tests.resources.dll',
    'nested/DeskBox.Tests.runtimeconfig.json', 'lib/testhost.exe', 'testhost.x86.dll',
    'xunit.assert.dll', 'tools/xunit.runner.visualstudio.testadapter.dll',
    'Microsoft.TestPlatform.CoreUtilities.dll', 'Microsoft.VisualStudio.TestPlatform.ObjectModel.dll',
    'skills/deskbox-widget/scripts/deskbox-install.ps1'
)
foreach ($path in $invalid) {
    try {
        & $guard -Paths ($valid + $path)
    }
    catch {
        if ($_.Exception.Message -ne "DeskBox retail payload includes test or Agent files: $path") {
            throw
        }
        continue
    }
    throw "The release check accepted an invalid path: $path"
}
Write-Host "Retail payload checks passed ($($valid.Count) allowed, $($invalid.Count) rejected)."
