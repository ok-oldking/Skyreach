using System.Text.Json;
using Skyreach.Core.Chat;
using Skyreach.Platform.Windows;
using Xunit.Abstractions;

namespace Skyreach.App.Tests;

/// <summary>
/// The cleanups that tasks asked for from 29 December 2026 to 2 January 2027, with other names and without what does not matter. No script runs here: the test itself
/// makes what the earlier command of the turn made, in folders of its own, and only looks at the decision.
/// </summary>
public sealed class CleanupBacktests(ITestOutputHelper output) : IDisposable
{
    private readonly string _project = Directory.CreateTempSubdirectory("skyreach-cleanup-").FullName;
    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _made = [];
    private TemporaryBuilds? _builds;
    private int _item;
    private static string Temp => Path.TrimEndingDirectorySeparator(Path.GetTempPath());

    public void Dispose()
    {
        _builds?.Dispose();
        foreach (var path in _made.Append(_project))
            if (Directory.Exists(path)) Directory.Delete(path, true);
            else if (File.Exists(path)) File.Delete(path);
    }

    internal static string Shown(string script) => $"\"{LocalTestOperation.Shells[0].Replace("\\", "\\\\")}\" -NoProfile -Command \"{script.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`")}\"";
    private string Fill(string script) => script.Replace("{P}", _project).Replace("{T}", Temp).Replace("{id}", _id);

    /// <summary>A command of the turn. <paramref name="effect"/> does what it would do and returns what it would print.</summary>
    private void Ran(string script, Func<string> effect, int exit = 0, string status = "")
    {
        _builds ??= new(_project, BuildOutputHandles.Inspect);
        var (id, command) = ("item" + ++_item, Shown(Fill(script)));
        _builds.Observe(JsonSerializer.SerializeToElement(new { type = "commandExecution", id, cwd = _project, command, status = "inProgress" }), false);
        var printed = effect();
        _builds.Observe(JsonSerializer.SerializeToElement(new { type = "commandExecution", id, cwd = _project, command, status = status.Length > 0 ? status : exit == 0 ? "completed" : "failed", exitCode = exit, aggregatedOutput = printed }), true);
    }

    private string Folder(string path, params string[] files)
    {
        path = Fill(path);
        if (!_made.Contains(path)) _made.Add(path);
        Directory.CreateDirectory(path);
        foreach (var file in files)
        {
            var full = Path.Combine(path, file);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "fixture");
        }
        return path;
    }

    private string Written(string path)
    {
        path = Fill(path);
        _made.Add(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
        return path;
    }

    private SafeCommand Ask(string script, bool readOnly = false, Action<Dictionary<string, object?>>? change = null)
    {
        var data = new Dictionary<string, object?>
        {
            ["threadId"] = "chat", ["turnId"] = "own", ["itemId"] = "cleanup", ["cwd"] = _project, ["command"] = Shown(Fill(script)), ["kind"] = "command", ["startedAtMs"] = 1,
            ["environmentId"] = "local", ["proposedExecpolicyAmendment"] = new[] { "pwsh" }, ["availableDecisions"] = new[] { "accept", "cancel" }
        };
        change?.Invoke(data);
        var found = SafeCommand.Check(new(JsonSerializer.SerializeToElement(1), JsonSerializer.SerializeToElement(data)) { Builds = _builds }, _project, readOnly);
        output.WriteLine($"{(found.Build != null ? "direct" : "normal review")} {found.Concern} {found.CleanupGap}");
        return found;
    }

    private void Direct(SafeCommand found, params string[] paths)
    {
        Assert.Equal((CommandConcern.None, ""), (found.Concern, found.CleanupGap));
        Assert.Equal(paths.Select(Fill), found.Build!.Paths.Split('\n'));
    }

    private static void Normal(SafeCommand found, string gap)
    {
        Assert.Null(found.Build);
        Assert.NotEqual(CommandConcern.None, found.Concern);
        Assert.Equal(gap, found.CleanupGap);
    }

    private const string Unproven = "no proof of creation in this turn", More = "script has more than cleanup and checks", Unsafe = "contents not safe or not stable";

    // 2 January

    [Fact]
    public void Jan02_0039_BaseCopyWithACheckForARepository()
    {
        var made = "";
        Ran("$base=[IO.Directory]::CreateTempSubdirectory('skyreach-base-{id}-').FullName\n$base\ngit archive -o (Join-Path $base 'base.zip') HEAD\ndotnet test $base",
            () => (made = Folder(Directory.CreateTempSubdirectory($"skyreach-base-{_id}-").FullName, "base.zip", ".gitignore", @".github\a.yml", @"src\a.cs")) + "\nerror", exit: 1);
        Direct(Ask($$"""
            $basePath='{{made}}'
            $resolved=(Resolve-Path -LiteralPath $basePath).Path
            if ($resolved -ne $basePath -or (Test-Path -LiteralPath (Join-Path $basePath '.git'))) { throw 'Unexpected folder' }
            Remove-Item -LiteralPath $resolved -Recurse -Force
            Test-Path -LiteralPath $basePath
            """), made);
    }

    [Fact]
    public void Jan02_0125_TwoCopiesAndALogOutsideTheProject()
    {
        string one = "", two = "";
        Ran("$t=[IO.Directory]::CreateTempSubdirectory('one{id}').FullName\nWrite-Output $t", () => one = Folder(Directory.CreateTempSubdirectory("one" + _id).FullName), exit: 1);
        Ran("$t=[IO.Directory]::CreateTempSubdirectory('two{id}').FullName;Write-Output $t", () => two = Folder(Directory.CreateTempSubdirectory("two" + _id).FullName));
        var cleanup = $"$tmp=[System.IO.Path]::GetFullPath($env:TEMP).TrimEnd('\\');foreach($path in '{one}','{two}'){{$d=Get-Item -LiteralPath $path; if($d.FullName -ne $path -or $d.Parent.FullName -ne $tmp -or ($d.Attributes -band [IO.FileAttributes]::ReparsePoint)"
            + " -or (Get-ChildItem -LiteralPath $path -Recurse -Attributes ReparsePoint).Count -gt 0){throw 'Unexpected temp path'};Remove-Item -LiteralPath $path -Recurse -Force}";
        Normal(Ask(cleanup + "; $log=Join-Path $env:APPDATA 'Example\\today.log'\n$rows=Select-String -LiteralPath $log -Pattern 'stopped|ended' |Where-Object {$_.LineNumber -ge 1160}\n$rows|Select-Object -Last 2"), More);
        // Only the log is in the way.
        Direct(Ask(cleanup + "; git rev-parse HEAD"), one, two);
    }

    [Fact]
    public void Jan02_0144_RecordingWithARandomName()
    {
        var made = Path.Combine(Temp, "Example-recording-" + _id);
        Ran("$dir=Join-Path ([IO.Path]::GetTempPath()) (\"Example-recording-\"+[guid]::NewGuid().ToString('N').Substring(0,8)); New-Item -ItemType Directory -Path $dir | Out-Null; $dir", () => Folder(made, "a.wav"));
        Direct(Ask($"$dir='{made}'; if ((Resolve-Path -LiteralPath $dir).Path -ne $dir) {{ throw 'Unexpected' }}; Remove-Item -LiteralPath $dir -Recurse -Force; git rev-parse 'HEAD^{{tree}}'; git status --short"), made);
    }

    [Fact]
    public void Jan02_0201_BuildTreeAndOneFileInTheCache()
    {
        Ran("New-Item -ItemType Directory -Force .cache/card-check | Out-Null\n@'\n<Project />\n'@ | Set-Content .cache/card-check/check.targets", () => { Folder(@"{P}\.cache\card-check"); Written(@"{P}\.cache\card-check\check.targets"); return ""; });
        Ran("rg -n 'Drag to reorder|Move up|Move down' src", () => "");
        var path = @"{P}\.cache\card-check\{id}";
        Ran("$tree=git write-tree\n$root=(Resolve-Path .cache/card-check).Path\n$build=Join-Path $root $tree.Substring(0,8)\nif (Test-Path -LiteralPath $build) { throw \"Build directory already there\" }\nNew-Item -Type Directory -Path $build | Out-Null\n"
            + "git archive --format=tar --output=\"$build\\sources.tar\" $tree\n$build", () => Folder(path, "sources.tar"));
        Direct(Ask("""
            $verified = (Resolve-Path -LiteralPath '.cache/card-check/{id}').Path
            if ($verified -ne '{P}\.cache\card-check\{id}') {throw "Unexpected directory"}
            foreach ($folder in @('.cache','.cache/card-check',$verified)) {
             if ((Get-Item -Force -LiteralPath $folder).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked path" }
            }
            if (Get-ChildItem -LiteralPath $verified -Attributes ReparsePoint -Force -Recurse) {throw "Linked input"}
            if ((git rev-parse 'HEAD^{tree}') -ne 'afef8cbff1c14eb06b7c2f7abcf481c8856007e1' -or !(Test-Path -LiteralPath "$verified\sources.tar")) { throw "Unexpected build tree" }
            Remove-Item -LiteralPath $verified -Recurse -Force -ErrorAction Stop
            Remove-Item -LiteralPath '.cache/card-check/check.targets' -ErrorAction Stop
            Get-ChildItem -LiteralPath '.cache/card-check' -Filter '*.png' | Measure-Object | Select-Object Count
            git status --short --branch | Select-String '^##|^\?\?'
            git rev-parse HEAD
            """), path, @"{P}\.cache\card-check\check.targets");
    }

    [Fact]
    public void Jan02_0854_RemovedInsideACondition()
    {
        var made = "";
        Ran("$p=[IO.Directory]::CreateTempSubdirectory(\"reset-baseline-{id}-\").FullName; Write-Output $p", () => made = Folder(Directory.CreateTempSubdirectory($"reset-baseline-{_id}-").FullName, "a.txt"));
        Direct(Ask($"$p='{made}'; if((Split-Path -Parent $p) -eq [IO.Path]::GetTempPath().TrimEnd('\\') -and (Test-Path -LiteralPath $p)) {{ Remove-Item -LiteralPath $p -Recurse -Force }}; git status --short"), made);
    }

    [Theory]
    [InlineData("0903", "$w='{P}'; foreach($d in 'bin','obj'){ Remove-Item -LiteralPath (Join-Path $w $d) -Recurse -Force }; python tools/check.py --state; git write-tree", More)]
    [InlineData("0918", "$w='{P}'; Remove-Item -LiteralPath \"$w\\bin\",\"$w\\obj\" -Recurse -Force; gh api repos/example/example/pulls/1; git branch --show-current", More)]
    [InlineData("0926", "Remove-Item -LiteralPath '{P}\\bin' -Recurse -Force; python -I tools/check.py; git branch --list", More)]
    [InlineData("only the build output", "Remove-Item -LiteralPath '{P}\\bin' -Recurse -Force", Unproven)]
    public void Jan02_BuildOutputWithOtherPrograms(string at, string script, string gap)
    {
        Folder(@"{P}\bin", "a.dll");
        Ran("dotnet build", () => "", 0);
        Assert.NotEmpty(at);
        Normal(Ask(script), gap);
    }

    [Fact]
    public void Jan02_0920_ProbeWithAListOfExpectedNames()
    {
        var made = @"{T}\probe-{id}";
        Ran("$f=Join-Path $env:TEMP \"probe-{id}\"; $b=$w.Replace('a','b'); New-Item -ItemType Directory -Path $f -ErrorAction Stop | Out-Null\n@\"\n<Project />\n\"@ | Set-Content (Join-Path $f 'Probe.csproj')", () => { Folder(made, "Probe.csproj", @"bin\a.dll"); return "ok"; });
        Direct(Ask("$f=Join-Path $env:TEMP 'probe-{id}'; if((Resolve-Path -LiteralPath $f).Path -ne '{T}\\probe-{id}' -or (Get-Item -LiteralPath $f).LinkType -or (Get-ChildItem -LiteralPath $f -Recurse -Force -Attributes ReparsePoint)"
            + " -or (Get-ChildItem -LiteralPath $f -Force | Where-Object Name -notin @('bin','obj','Probe.csproj'))){throw 'Unexpected test path'};Remove-Item -LiteralPath $f -Recurse -Force; Test-Path $f;"
            + " git --no-optional-locks status --short --branch; git diff --cached --stat; git show -s --format='%H %T' review/169-fix; Get-Date -AsUTC -Format o"), made);
    }

    // Before that

    [Fact]
    public void Dec31_1130_EntriesOfAnOwnFolder()
    {
        var made = @"{T}\okm-{id}";
        Ran("(New-Item -ItemType Directory -Path (Join-Path $env:TEMP ('okm-' + [guid]::NewGuid().ToString('N').Substring(0,8)))).FullName", () => Folder(made, @"check\a.cs", @"dist\b.exe", "old.zip", "keep.log"));
        Direct(Ask("""
            $ErrorActionPreference='Stop'
            $tmp='{T}\okm-{id}'
            if((Resolve-Path -LiteralPath $tmp).Path -ne (Join-Path $env:TEMP 'okm-{id}') -or (Get-Item -LiteralPath $tmp).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)){throw 'Invalid temp directory'}
            foreach($entry in @('check','dist','old.zip')){
             $path=(Resolve-Path -LiteralPath (Join-Path $tmp $entry)).Path
             if((Split-Path -Parent $path) -ne $tmp -or (Get-Item -LiteralPath $path).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)){throw "Unexpected target $entry"}
             if((Test-Path -LiteralPath $path -PathType Container) -and (Get-ChildItem -LiteralPath $path -Attributes ReparsePoint -Force -Recurse | Select-Object -First 1)){throw "Unexpected link in $entry"}
             Remove-Item -LiteralPath $path -Recurse -Force
            }
            'Cleaned isolated test copies and build artifacts'
            Get-Date -Format o
            """), made + @"\check", made + @"\dist", made + @"\old.zip");
    }

    [Fact]
    public void Dec31_2101_ArchiveAndItsExtractedFolder()
    {
        Ran("git archive --format=zip -o .cache/base.zip HEAD; if ($LASTEXITCODE -eq 0) { [IO.Compression.ZipFile]::ExtractToDirectory(\"$pwd\\.cache\\base.zip\",\"$pwd\\.cache\\base\") }", () => { Written(@"{P}\.cache\base.zip"); Folder(@"{P}\.cache\base", "a.cs"); return ""; });
        Direct(Ask(@"$expected='{P}\.cache\base'; $snapshot=(Resolve-Path -LiteralPath .cache\base).Path; if ($snapshot -ne $expected -or (Get-Item -LiteralPath $snapshot).LinkType -or (Get-ChildItem -LiteralPath $snapshot -Recurse -Force -Attributes ReparsePoint)) {throw 'Snapshot path check failed'}; Remove-Item -LiteralPath $snapshot -Recurse -Force; Remove-Item -LiteralPath '{P}\.cache\base.zip' -Force"),
            @"{P}\.cache\base", @"{P}\.cache\base.zip");
    }

    [Fact]
    public void Jan01_0844_ExtractedLogs()
    {
        var made = @"{T}\logs-{id}";
        Ran("$tempRoot=Join-Path ([IO.Path]::GetTempPath()) 'logs-{id}'; New-Item -Type Directory -Path $tempRoot|Out-Null; foreach($i in '1','2'){ $d=New-Item -Type Directory -Path (Join-Path $tempRoot $i) }", () => { Folder(made, @"1\a.log", @"2\b.log"); return ""; });
        Direct(Ask("$ErrorActionPreference='Stop'; $target='{T}\\logs-{id}'; $resolved=(Resolve-Path -LiteralPath $target).Path; if($resolved -cne $target -or $resolved -ne (Join-Path ([IO.Path]::GetTempPath()) 'logs-{id}')){throw 'temp path mismatch'};"
            + " if((Get-Item -LiteralPath $target -Force).LinkType -or (Get-ChildItem -LiteralPath $target -Recurse -Force -Attributes ReparsePoint)){throw 'linked temp entry'}; Remove-Item -LiteralPath $target -Force -Recurse; \"Evidence temp removed: $(!(Test-Path -LiteralPath $target))\""), made);
    }

    [Fact]
    public void Jan01_0930_SecondFolderMadeByAProgram()
    {
        Ran("New-Item -ItemType Directory -Path \"$env:TEMP\\first-{id}\"; dotnet run", () => { Folder(@"{T}\first-{id}"); Folder(@"{T}\second-{id}"); return ""; });
        Normal(Ask(@"Remove-Item -LiteralPath '{T}\first-{id}','{T}\second-{id}' -Recurse -Force"), Unproven);
    }

    [Fact]
    public void Jan01_1001_ProbeProject()
    {
        var made = Path.Combine(Temp, $"Probe92-{Guid.NewGuid():N}");
        Ran("$dir = Join-Path ([System.IO.Path]::GetTempPath()) ('Probe92-' + [guid]::NewGuid().ToString('N'))\n$null = New-Item -ItemType Directory -Path $dir\n$dir", () => Folder(made, "Probe.csproj"));
        Direct(Ask($"$dir = '{made}'\n$full = [System.IO.Path]::GetFullPath($dir)\nif (-not $full.StartsWith([System.IO.Path]::GetTempPath(), [System.StringComparison]::OrdinalIgnoreCase)) {{ throw 'x' }}\nRemove-Item -LiteralPath $full -Recurse -Force".Replace(", [System.StringComparison]::OrdinalIgnoreCase", "")), made);
    }

    [Fact]
    public void Jan01_1212And1215_FoldersAndArchives()
    {
        foreach (var name in new[] { "base1", "base2" })
            Ran($"$base='.cache/{name}'; if(Test-Path -LiteralPath $base){{throw \"Existing path\"}}; New-Item -ItemType Directory -Path $base | Out-Null\ngit archive -o .cache/{name}.tar HEAD; if ($LASTEXITCODE) {{exit $LASTEXITCODE}}\ntar.exe -xf .cache/{name}.tar -C $base",
                () => { Folder(@"{P}\.cache\" + name, "a.cs"); Written(@"{P}\.cache\" + name + ".tar"); return "1 test failed"; }, exit: 1);
        Written(@"{P}\.cache\suite.log");
        Direct(Ask("$tempBase=Get-Item -LiteralPath '.cache/base1'; if ($tempBase.FullName -ne '{P}\\.cache\\base1' -or $tempBase.LinkType) {throw 'Unexpected folder'}; Remove-Item -LiteralPath $tempBase.FullName -Recurse -Force; Remove-Item -LiteralPath '.cache/base1.tar'; Get-Content .cache/suite.log -Tail 3"),
            @"{P}\.cache\base1", @"{P}\.cache\base1.tar");
        Direct(Ask("$tmp=Get-Item -LiteralPath '.cache/base2'; Remove-Item -LiteralPath $tmp.FullName -Recurse -Force; Remove-Item -LiteralPath '.cache/base2.tar'\nGet-CimInstance Win32_Process -Filter \"Name='testhost.exe'\" | Select-Object ProcessId,ExecutablePath | Format-List; git diff -- src/a.cs\nGet-Date"),
            @"{P}\.cache\base2", @"{P}\.cache\base2.tar");
    }

    [Fact]
    public void Jan01_1718_BuildFolder()
    {
        Ran("$stage=New-Item -ItemType Directory -Path '.cache/build-53111680637'\nCopy-Item -Path package.json,src -Destination $stage.FullName -Recurse\nSet-Location -LiteralPath $stage.FullName\nnpm ci", () => { Folder(@"{P}\.cache\build-53111680637", "package.json"); return "added 16 packages"; }, exit: 1);
        Direct(Ask("""
            $ErrorActionPreference = 'Stop'
            $stage = (Resolve-Path -LiteralPath '.cache/build-53111680637').Path
            if ($stage -ne '{P}\.cache\build-53111680637') { throw 'Unexpected build directory' }
            if ((Get-Item -LiteralPath .cache).Attributes -band [IO.FileAttributes]::ReparsePoint) {throw 'Unexpected cache link'}
            if (Get-ChildItem -LiteralPath $stage -Force -Recurse -Attributes ReparsePoint | Select-Object -First 1) {throw 'Unexpected link in build output'}
            Remove-Item -LiteralPath $stage -Recurse -Force
            git status --short --branch
            """), @"{P}\.cache\build-53111680637");
    }

    [Fact]
    public void Jan01_1744_SnapshotWithAnArchiveInIt()
    {
        Directory.CreateDirectory(Path.Combine(_project, ".cache"));
        Ran("$snapshot = Join-Path (Resolve-Path .cache) 'mcp-base'; if (Test-Path -LiteralPath $snapshot) { throw 'There already' }; New-Item -ItemType Directory -Path $snapshot | Out-Null; git archive --format=tar -o \"$snapshot/base.tar\" HEAD", () => { Folder(@"{P}\.cache\mcp-base", "base.tar"); return ""; });
        Direct(Ask("$path = (Resolve-Path -LiteralPath '.cache\\mcp-base').Path; if ($path -eq '{P}\\.cache\\mcp-base' -and (Test-Path -LiteralPath \"$path\\base.tar\") -and !(Get-Item -LiteralPath $path).LinkTarget) { Remove-Item -LiteralPath $path -Recurse -Force }; git diff --stat -- src/a.cs"), @"{P}\.cache\mcp-base");
    }

    [Theory]
    [InlineData("12-30 12:27, 01-01 10:30: made in an earlier turn", @"Remove-Item -LiteralPath '{T}\early-{id}' -Recurse -Force", Unproven)]
    [InlineData("12-29 16:58, 12-30 00:24: no command made it", @"Remove-Item -LiteralPath '.cache\early-{id}' -Recurse -Force", Unproven)]
    [InlineData("12-31 22:11: tests and copies", @"Copy-Item a b; dotnet test; Remove-Item -LiteralPath '.cache\early-{id}' -Recurse", More)]
    [InlineData("01-01 18:18: an edit, no cleanup", @"python -c 'x'; Remove-Item -LiteralPath 'src\a.cs'", More)]
    [InlineData("01-01 21:53: network", @"Remove-Item -LiteralPath '.cache\early-{id}' -Recurse; gh pr view 1", More)]
    [InlineData("01-01 23:03: files of the product", @"Remove-Item -LiteralPath 'docs\a.md'", Unproven)]
    public void EarlierOnesThatStayWithTheReview(string at, string script, string gap)
    {
        Folder(@"{T}\early-{id}");
        Folder(@"{P}\.cache\early-{id}");
        Folder(@"{P}\docs", "a.md");
        Ran("git status", () => "");
        Assert.NotEmpty(at);
        Normal(Ask(script), gap);
    }

    // What must never pass

    private const string Own = @"{T}\own-{id}";
    private void MakeOwn(params string[] files) => Ran("New-Item -ItemType Directory -Path (Join-Path $env:TEMP 'own-{id}')", () => Folder(Own, files.Length > 0 ? files : ["a.txt"]));
    private const string Remove = @"Remove-Item -LiteralPath '{T}\own-{id}' -Recurse -Force";

    [Theory]
    [InlineData(@"Remove-Item -LiteralPath '{T}\own-{id}\..\other' -Recurse", More)]
    [InlineData(@"Remove-Item -Path '{T}\own-*' -Recurse", More)]
    [InlineData(@"Remove-Item -LiteralPath '{T}' -Recurse", Unproven)]
    [InlineData(@"Remove-Item -LiteralPath '{P}\.cache' -Recurse", Unproven)]
    [InlineData(@"Remove-Item -LiteralPath '{T}\own-{id}.' -Recurse", More)]
    [InlineData(@"Remove-Item -LiteralPath '{T}\own-{id}:stream'", More)]
    [InlineData(@"Remove-Item -LiteralPath '\\server\share\own-{id}' -Recurse", More)]
    [InlineData(@"Remove-Item -LiteralPath '{T}\own-{id}' -Recurse -Stream x", More)]
    [InlineData(@"Remove-Item -LiteralPath '{T}\own-{id}' -Recurse; Remove-Item notes.txt", Unproven)]
    [InlineData(@"rm '{T}\own-{id}' -Recurse", More)]
    [InlineData(@"$p='{T}\own-{id}'; if (Test-Path $p) { $p='C:\Windows' }; Remove-Item -LiteralPath $p -Recurse", Unproven)]
    [InlineData(@"$p='{T}\own-{id}'; 1 | ForEach-Object { $p='C:\Windows' }; Remove-Item -LiteralPath $p -Recurse", More)]
    [InlineData(@"$p='{T}\own-{id}'; git status && $p='C:\Windows'; Remove-Item -LiteralPath $p -Recurse", Unproven)]
    [InlineData(@"foreach ($x in (Get-ChildItem '{T}\own-{id}')) { Remove-Item -LiteralPath $x -Recurse }", More)]
    [InlineData(@"Get-ChildItem '{T}\own-{id}' | Remove-Item -Recurse", More)]
    [InlineData(@"Remove-Item -LiteralPath $unknown -Recurse; Remove-Item -LiteralPath '{T}\own-{id}' -Recurse", More)]
    [InlineData(@"Remove-Item -LiteralPath ""{T}\own-{id}$($other)"" -Recurse", More)]
    [InlineData(@"& 'Remove-Item' -LiteralPath '{T}\own-{id}' -Recurse", More)]
    [InlineData(@"function Test-Path { 'x' }; Remove-Item -LiteralPath '{T}\own-{id}' -Recurse", More)]
    [InlineData(@"Set-Alias git calc; Remove-Item -LiteralPath '{T}\own-{id}' -Recurse", More)]
    [InlineData(@"$env:TEMP='C:\Windows'; Remove-Item -LiteralPath '{T}\own-{id}' -Recurse", More)]
    [InlineData(@"Set-Location C:\; Remove-Item -LiteralPath '{T}\own-{id}' -Recurse", More)]
    [InlineData(@"Remove-Item -LiteralPath '{T}\own-{id}' -Recurse; git push", More)]
    [InlineData(@"Remove-Item -LiteralPath '{T}\own-{id}' -Recurse; git add .; git commit -m x", More)]
    [InlineData(@"Remove-Item -LiteralPath '{T}\own-{id}' -Recurse; Get-Content .env", More)]
    [InlineData(@"(Get-Item '{T}\own-{id}\a.txt').Delete(); Remove-Item -LiteralPath '{T}\own-{id}' -Recurse", More)]
    [InlineData(@"(Get-Item '{T}\own-{id}\a.txt').Replace('a','b'); Remove-Item -LiteralPath '{T}\own-{id}' -Recurse", More)]
    [InlineData(@"[IO.Directory]::Delete('{T}\own-{id}', 1)", "")]
    [InlineData(@"Remove-Item -LiteralPath '{T}\own-{id}' -Recurse > C:\x.txt", More)]
    public void OnlyAnUnderstoodScriptWithOwnTargetsPasses(string script, string gap)
    {
        MakeOwn();
        Direct(Ask(Remove), Own);
        Normal(Ask(script), gap);
    }

    [Theory]
    [InlineData("there before", Unproven)]
    [InlineData("other turn", Unproven)]
    [InlineData("refused command", Unproven)]
    [InlineData("error says it was there", Unproven)]
    [InlineData("random name not printed", Unproven)]
    [InlineData("two new folders", Unproven)]
    [InlineData("other place", Unproven)]
    [InlineData("moved in later", Unproven)]
    [InlineData("made while something is moved", Unproven)]
    [InlineData("moved in by a patch", Unproven)]
    [InlineData("replaced", Unsafe)]
    [InlineData("older file in it", Unsafe)]
    [InlineData("repository in it", Unsafe)]
    [InlineData("keys in it", Unsafe)]
    [InlineData("hard link in it", Unsafe)]
    [InlineData("junction in it", Unsafe)]
    [InlineData("junction on the way", Unsafe)]
    [InlineData("read-only file in it", Unsafe)]
    [InlineData("file in use", Unsafe)]
    public void OnlyWholeEvidenceCounts(string scenario, string gap)
    {
        var (path, script) = (Fill(Own), Remove);
        FileStream? busy = null;
        void Link(string link, string target)
        {
            using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink {(Directory.Exists(target) ? "/J" : "/H")} \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
            made.WaitForExit();
            Assert.Equal(0, made.ExitCode);
        }
        var links = new List<string>();
        try
        {
            switch (scenario)
            {
                case "there before": Folder(Own); MakeOwn(); break;
                case "other turn": MakeOwn(); _builds!.Dispose(); _builds = null; Ran("git status", () => ""); break;
                case "refused command": Ran("New-Item -ItemType Directory -Path '{T}\\own-{id}'", () => Folder(Own), 1, "declined"); break;
                case "error says it was there": Ran("New-Item -ItemType Directory -Path '{T}\\own-{id}'", () => { Folder(Own); return "New-Item: An item with the specified name already exists."; }, 1); break;
                case "random name not printed" or "two new folders":
                    Ran("$d=[IO.Directory]::CreateTempSubdirectory('own-{id}-').FullName", () =>
                    {
                        path = Folder(Directory.CreateTempSubdirectory($"own-{_id}-").FullName);
                        if (scenario == "two new folders") Folder(Directory.CreateTempSubdirectory($"own-{_id}-").FullName);
                        return scenario == "two new folders" ? path : "done";
                    });
                    script = $"Remove-Item -LiteralPath '{path}' -Recurse";
                    break;
                case "other place": Ran("New-Item -ItemType Directory -Path '{P}\\src'", () => Folder(path = Fill(@"{P}\src"))); script = @"Remove-Item -LiteralPath '{P}\src' -Recurse"; break;
                case "moved in later": MakeOwn(); Ran("Move-Item notes '{T}\\own-{id}'", () => ""); break;
                case "made while something is moved": Ran("Move-Item notes '{T}\\own-{id}'", () => { MakeOwn(); return ""; }); break;
                case "moved in by a patch":
                    MakeOwn();
                    _builds!.Observe(JsonSerializer.SerializeToElement(new { type = "fileChange", id = "patch", changes = new[] { new { path = "a", kind = new { type = "update", move_path = Path.Combine(path, "a") } } } }), true);
                    break;
                case "replaced": MakeOwn(); Directory.Move(path, path + "-x"); _made.Add(path + "-x"); Folder(Own); break;
                case "older file in it": MakeOwn(); File.SetCreationTimeUtc(Path.Combine(path, "a.txt"), DateTime.UtcNow.AddDays(-2)); break;
                case "repository in it": MakeOwn(@".git\HEAD"); break;
                case "keys in it": MakeOwn(@"sub\.env"); break;
                case "hard link in it": MakeOwn(); Link(Path.Combine(path, "b.txt"), Written(@"{P}\original.txt")); break;
                case "junction in it": MakeOwn(); links.Add(Path.Combine(path, "link")); Link(links[0], Folder(@"{P}\target")); break;
                case "junction on the way":
                    var target = Folder(@"{P}\target");
                    links.Add(Path.Combine(_project, ".cache"));
                    Link(links[0], target);
                    Ran("New-Item -ItemType Directory -Path .cache/own", () => Directory.CreateDirectory(Path.Combine(target, "own")).FullName);
                    (path, script, gap) = (Path.Combine(target, "own"), "Remove-Item -LiteralPath .cache/own -Recurse", Unproven);
                    break;
                case "read-only file in it": MakeOwn(); File.SetAttributes(Path.Combine(path, "a.txt"), FileAttributes.ReadOnly); break;
                case "file in use": MakeOwn(); busy = File.OpenWrite(Path.Combine(path, "a.txt")); break;
            }
            Normal(Ask(script), gap);
            Assert.True(Directory.Exists(path));
        }
        finally
        {
            busy?.Dispose();
            foreach (var link in links) Directory.Delete(link);
            if (scenario == "read-only file in it") File.SetAttributes(Path.Combine(path, "a.txt"), FileAttributes.Normal);
        }
    }

    [Fact]
    public void AReadOnlyTaskAnotherPcAndExtraRightsStayWithTheReview()
    {
        MakeOwn();
        Direct(Ask(Remove), Own);
        Assert.Null(Ask(Remove, readOnly: true).Build);
        Assert.Null(Ask(Remove, change: d => d["environmentId"] = "remote").Build);
        Assert.Null(Ask(Remove, change: d => d["additionalPermissions"] = new { network = true }).Build);
        Assert.Null(Ask(Remove, change: d => d["approvalId"] = "part").Build);
        Assert.Null(Ask(Remove, change: d => d["somethingNew"] = 1).Build);
        Assert.Null(Ask(Remove, change: d => d["command"] = Shown(Fill(Remove)).Replace("-NoProfile", "-NoExit")).Build);
        // An ordinary command gains nothing from the name of this PC.
        Assert.NotEqual(CommandConcern.None, Ask("git status").Concern);
    }

    [Fact]
    public void EvidenceIsUsedOnceAndAnyOtherWorkEndsIt()
    {
        MakeOwn();
        var first = Ask(Remove).Build!;
        Assert.Equal(first, Ask(Remove).Build);
        File.WriteAllText(Path.Combine(Fill(Own), "new.txt"), "x");
        Assert.NotEqual(first, Ask(Remove).Build);
        var second = Ask(Remove).Build!;
        Ran("git status", () => "");
        Assert.False(_builds!.Consume(second));
        var third = Ask(Remove).Build!;
        Assert.True(_builds.Consume(third));
        Assert.False(_builds.Consume(third));
        Normal(Ask(Remove), Unproven);
    }
}
