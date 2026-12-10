param([string]$Root = (Get-Location).Path, [switch]$Apply)
$ErrorActionPreference = "Stop"
$files = @(
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BambooEntranceNorthEast/000_000.png'; Hash = 'B5ECD9366B48ACE2BB1B72C57E98357305B19B830FC5D8B126C6DBA4F9D9584D' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BambooEntranceNorthEast/Landscape.json'; Hash = '0ECE13335871AB7EF61891C927EE30C387CCFC58F60AA0AF2B124C201E3997D8' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BambooEntranceTransition/000_000.png'; Hash = '954BAFCA42144BDA7D862DAF8253532641A86CAB2EC28C3F62482A4A0801BB2C' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BambooEntranceTransition/Landscape.json'; Hash = '775C8D91A57F538C06E1A4B28B2195E94458FE162F54443E6848F21583358DBE' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BambooEntranceWest/000_000.png'; Hash = '3BFBF5CABA2E17392D608A3F46CB98C6836C02637496908233F48FA0A4DBE3C4' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BambooEntranceWest/Landscape.json'; Hash = 'EF7A2323E09BC607C4429683621D418D89BB7D94A6441A0613A8312319AB53FE' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BossArena/000_000.png'; Hash = 'B0AF17EC78CC04D69B048A4CF435023829B6E9803BF1F735524B93DBA2856AB1' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BossArena/Landscape.json'; Hash = '5BDF266C5EE77120E15E587D9D8D662F58940ABF3F75CFB41F1E2DBF9CB8AF7E' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BossNaturalStoneTransition/000_000.png'; Hash = '69D9E587610B35198522CED62B8B8CB410A6194E5315E05E6E4287371E802DDB' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BossNaturalStoneTransition/000_001.png'; Hash = 'EE3878313A580DE4D4F0E00412D0993A9276CD2D74AC47C8996D95F8D50D2182' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BossNaturalStoneTransition/001_000.png'; Hash = '49BFC99BBE2973A36E72253837C8B3496543B25F6533764D8D94BAA8E6D5AEFB' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BossNaturalStoneTransition/001_001.png'; Hash = '3113E61024B484AD653E183517B950536665980A28DDA6379F9DD9DAFCB24E09' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/BossNaturalStoneTransition/Landscape.json'; Hash = 'F5667F1D8E4644F77BC2C51DAEB1C6637C8F99A1BD89E2FE17381DD31CA1D9B8' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/000_000.png'; Hash = '2FC68464A5B19DE54D25F8E7EEA3E11AE4309C9EDE6FC16EDCE8053F447DC814' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/000_001.png'; Hash = 'FDC2C813C4B8873729DA64AA10D233F365097991D86BE6474021889B6B52CC7A' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/000_002.png'; Hash = 'FD7B19ED7D95FD75C51519B51B55014D2A8960D2A8813216B3F7F66AF084792E' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/001_000.png'; Hash = '21CD304B0BDB4E7B62373651E350AA023B7FDDAF4E8C5885B436EAA301771045' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/001_001.png'; Hash = '9153C512B74FC52931E63C166A904524D925731762BF104929D9312BC868C0B7' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/001_002.png'; Hash = 'DBE0EDE4D66957A59ED306B5E9111405CB8D9264D3077D42643A5C44C0B12C6B' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/002_000.png'; Hash = 'B318D8F5400E9907FAE99497981D420E033059EC6057389584AF96B2A16D500D' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/002_001.png'; Hash = '34A42F01C8DC985CF24C99EB9C463648C3D75B599D4797BE73C3329937E9B4AB' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/002_002.png'; Hash = '151A0852BBFD2754C3768DFA74FAB5965F6F41834C2A8598AC9CB72F1065E241' }
    @{ Path = 'GameViewer/Assets/Maps/Zone1/Ground/RemasterSouthwest/Landscape.json'; Hash = '075553F61FE44A47DAAA4C7A765F9EF46D3CE5A521CC634D9F759EC439C3337F' }
)
foreach ($f in $files) {
$p = Join-Path $Root $f.Path
if (Test-Path -LiteralPath $p -PathType Leaf) {
if ((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash -ne $f.Hash) { throw "Modified file: $p" }
}}
foreach ($f in $files) {
$p = Join-Path $Root $f.Path
if (Test-Path -LiteralPath $p -PathType Leaf) {
if ($Apply) { Remove-Item -LiteralPath $p } else { Write-Output $p }
}}