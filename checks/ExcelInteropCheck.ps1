param([Parameter(Mandatory = $true)][string]$PreviewDirectory)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore
$workbookPath = (Resolve-Path -LiteralPath (Join-Path $PreviewDirectory 'query-export.xlsx')).Path
$tsvPath = (Resolve-Path -LiteralPath (Join-Path $PreviewDirectory 'query-clipboard.tsv')).Path
$previousClipboard = [System.Windows.Clipboard]::GetDataObject()
$excel = $null
$openedBook = $null
$pastedBook = $null
$openedSheet = $null
$pastedSheet = $null
try {
    # Create a separate, hidden Excel instance; never attach to the user's open workbook.
    $excel = New-Object -ComObject Excel.Application
    $excel.Visible = $false
    $excel.DisplayAlerts = $false
    $excel.AutomationSecurity = 3
    $openedBook = $excel.Workbooks.Open($workbookPath, 0, $true)
    $openedSheet = $openedBook.Worksheets.Item(1)
    if ($openedSheet.UsedRange.Rows.Count -ne 5 -or $openedSheet.UsedRange.Columns.Count -ne 4) { throw 'Excel opened unexpected export dimensions' }
    $expectedHeader = -join ([char[]](0xC2DC, 0xD5D8, 0xBA85))
    if ($openedSheet.Range('A1').Value2 -ne $expectedHeader -or $openedSheet.Range('A2').Value2 -ne '=1+1' -or $openedSheet.Range('A2').HasFormula) { throw 'Excel header or literal text validation failed' }
    if ($openedSheet.Range('C2').Value2 -ne 99.25 -or -not $openedSheet.AutoFilterMode) { throw 'Excel numeric/filter validation failed' }
    $pastedBook = $excel.Workbooks.Add()
    $pastedSheet = $pastedBook.Worksheets.Item(1)
    [System.Windows.Clipboard]::SetText([System.IO.File]::ReadAllText($tsvPath))
    $pastedSheet.Paste($pastedSheet.Range('A1'))
    if ($pastedSheet.UsedRange.Rows.Count -ne 2 -or $pastedSheet.UsedRange.Columns.Count -ne 3) { throw 'Excel TSV paste dimensions failed' }
    if ($pastedSheet.Range('C1').Value2 -ne 99.25 -or $pastedSheet.Range('A1').Value2 -ne ([datetime]'2026-10-01').ToOADate()) { throw 'Excel TSV numeric/date conversion failed' }
    Write-Output 'PASS: real Excel opened XLSX with types/filter and pasted 2x3 TSV with date/number recognition.'
}
finally {
    if ($null -ne $pastedBook) { $pastedBook.Close($false) }
    if ($null -ne $openedBook) { $openedBook.Close($false) }
    if ($null -ne $excel) { $excel.Quit() }
    foreach ($ownedObject in @($pastedSheet, $openedSheet, $pastedBook, $openedBook, $excel)) {
        if ($null -ne $ownedObject) { [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($ownedObject) }
    }
    if ($null -ne $previousClipboard) { [System.Windows.Clipboard]::SetDataObject($previousClipboard, $true) } else { [System.Windows.Clipboard]::Clear() }
}
