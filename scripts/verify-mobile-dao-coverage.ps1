# Compares the Kotlin Room DAO method surface with the Windows C# DAOs.
#
# Reports methods present in OwnTV_Core but missing from the Windows port, plus C# methods that do not
# correspond to a Room method. Run at the end of a DAO port or after refreshing the reference.
param(
    [string]$KotlinDaoDirectory = 'C:\Users\GMR\AppData\Local\Temp\opencode\OwnTV_Core\core\src\main\java\tv\own\owntv\core\database\dao',
    [string]$WindowsDaoDirectory = (Join-Path $PSScriptRoot '..\src\OwnTV.Infrastructure.Storage\Mobile\Daos')
)

if (-not (Test-Path -LiteralPath $KotlinDaoDirectory)) {
    throw "Kotlin DAO directory not found: $KotlinDaoDirectory"
}

function Convert-ToPascalCase([string]$name) {
    if ([string]::IsNullOrEmpty($name)) { return $name }
    return $name.Substring(0, 1).ToUpperInvariant() + $name.Substring(1)
}

# Kotlin file -> C# file when the names differ.
$aliases = @{
    'ProfileDaoExtensions' = 'ProfileDao'
}

$problems = [System.Collections.Generic.List[string]]::new()
$checked = 0

foreach ($kotlinFile in Get-ChildItem -LiteralPath $KotlinDaoDirectory -Filter '*Dao.kt') {
    $baseName = $kotlinFile.BaseName
    $csName = if ($aliases.ContainsKey($baseName)) { $aliases[$baseName] } else { $baseName }
    $csPath = Join-Path $WindowsDaoDirectory "$csName.cs"

    if (-not (Test-Path -LiteralPath $csPath)) {
        $problems.Add("missing C# DAO: $csName.cs")
        continue
    }

    $kotlin = Get-Content -LiteralPath $kotlinFile.FullName -Raw
    $csharp = Get-Content -LiteralPath $csPath -Raw

    $kotlinMethods = [regex]::Matches($kotlin, '(?m)^\s*(?:suspend\s+)?fun\s+(?:<[^>]+>\s*)?(\w+)\s*\(') |
        ForEach-Object { [pscustomobject]@{ Kotlin = $_.Groups[1].Value; CSharp = (Convert-ToPascalCase $_.Groups[1].Value) + 'Async' } } |
        Sort-Object -Unique Kotlin

    $csharpMethods = [regex]::Matches($csharp, 'public static(?: async)? Task[^\(]*?(\w+)\s*\(') |
        ForEach-Object { $_.Groups[1].Value } |
        Sort-Object -Unique

    foreach ($method in $kotlinMethods) {
        $checked++
        if ($csharpMethods -notcontains $method.CSharp) {
            $problems.Add("$($csName): missing $($method.CSharp) (Room: $($method.Kotlin))")
        }
    }

    $expectedCSharp = $kotlinMethods.CSharp
    foreach ($method in $csharpMethods) {
        if ($expectedCSharp -notcontains $method -and $method -ne 'ResolveExistingProfileIdAsync') {
            $problems.Add("$($csName): unexpected $method")
        }
    }
}

Write-Output "Checked $checked Room DAO methods."
if ($problems.Count -eq 0) {
    Write-Output 'DAO surface matches the Room reference.'
    exit 0
}

$problems | ForEach-Object { Write-Output $_ }
exit 1
