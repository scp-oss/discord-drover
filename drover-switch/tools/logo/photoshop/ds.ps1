$log = 'C:\cft\dslogo\ps.log'
"start $(Get-Date)" | Out-File $log
try {
  $app = New-Object -ComObject Photoshop.Application
  "com ok: $($app.Version)" | Out-File $log -Append
  $app.DoJavaScriptFile('C:\cft\dslogo\ds.jsx') | Out-Null
  "jsx done" | Out-File $log -Append
} catch { "ERR: $($_.Exception.Message)" | Out-File $log -Append
  Get-ChildItem 'Registry::HKEY_CLASSES_ROOT' -ErrorAction SilentlyContinue | ? { $_.PSChildName -like 'Photoshop.Application*' } | % { "clsid key: $($_.PSChildName)" } | Out-File $log -Append }
