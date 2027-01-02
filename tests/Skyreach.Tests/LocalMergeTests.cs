using System.Diagnostics;
using Skyreach.Core.Chat;

namespace Skyreach.Tests;

[Collection("Merges 1")]
public sealed class LocalMergeTests : ParallelWork
{
    [Fact]
    public async Task HandoverTestsKeepTheLocal106LinesAfterTheSpeechRefactor()
    {
        const string file = "tests/HandoverTests.cs";
        Git(_project, "config", "core.autocrlf", "true");
        var source = Enumerable.Range(1, 530).Select(i => $"// original {i}").ToList();
        var inserted = Enumerable.Range(1, 106).Select(i => $"// conversation {i}").ToArray();
        static string Text(IEnumerable<string> lines) => string.Join("\r\n", lines) + "\r\n";
        Write(_project, file, Text(source));
        Commit(_project, "Original", file);
        Write(_project, file, Text(source.Take(511).Concat(inserted).Concat(source.Skip(511))));
        await using var tasks = Merging();
        tasks.Start();
        var (id, run) = await BesideAsync(tasks);
        source.RemoveRange(492, 8);
        source.InsertRange(485, Enumerable.Range(1, 54).Select(i => $"// speech {i}"));
        source.Insert(1, "using System;");
        Write(run.Folder, file, Text(source));
        Commit(run.Folder, "Speech", file);
        End(run);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.Equal("", Git(_project, "diff", "--cached", "--name-only"));
        Assert.Equal($"106\t0\t{file}", Git(_project, "diff", "--numstat"));
        source.InsertRange(source.IndexOf("// original 512"), inserted);
        Assert.Equal(Text(source), File.ReadAllText(Path.Combine(_project, file)));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("duplicate")]
    [InlineData("reversal")]
    public async Task LandingKeepsTheTwoLocalLayers(string kind)
    {
        var original = ReadFile(_project, "shared.txt");
        var incoming = original.Replace("two", "TTS");
        var staged = original.Replace("five", "staged");
        var working = kind switch
        {
            "partial" => staged.Replace("eight", "working"),
            "duplicate" => incoming,
            _ => original
        };
        if (kind is "partial" or "reversal")
        {
            Write(_project, "shared.txt", staged);
            Git(_project, "add", "shared.txt");
        }
        else staged = original;
        Write(_project, "shared.txt", working);
        Write(_project, "other.txt", "another staged file");
        Git(_project, "add", "other.txt");
        Write(_project, "other.txt", "another edit");
        await using var tasks = Merging();
        tasks.Start();
        var (id, run) = await BesideAsync(tasks);
        Assert.Contains(tasks.Merges.Find(id)!.LocalEdits, e => e.File == "shared.txt");
        Write(run.Folder, "shared.txt", incoming);
        Write(run.Folder, "old.txt", "another change\n");
        Write(run.Folder, "added.txt", "new\n");
        var commit = Commit(run.Folder, "Speech", "shared.txt", "added.txt", "old.txt");
        End(run);
        await MergeAsync(tasks, id, MergeState.Merged);
        Assert.True(InMain(commit));
        Assert.Equal(incoming.Trim(), Git(_project, "show", "HEAD:shared.txt"));
        Assert.Equal(staged.Replace("two", "TTS").Trim(), Git(_project, "show", ":shared.txt"));
        Assert.Equal(working.Replace("two", "TTS"), ReadFile(_project, "shared.txt"));
        Assert.Equal("another staged file", Git(_project, "show", ":other.txt"));
        Assert.Equal("another edit", ReadFile(_project, "other.txt"));
        Assert.Equal("another change\n", ReadFile(_project, "old.txt"));
        Assert.Equal("new\n", ReadFile(_project, "added.txt"));
        Assert.Equal("", Git(_project, "status", "--porcelain", "--", "old.txt", "added.txt"));
    }

    [Theory]
    [InlineData("working")]
    [InlineData("index")]
    [InlineData("conflict")]
    [InlineData("staged-conflict")]
    [InlineData("ref-lock")]
    [InlineData("hardlink")]
    public async Task NoPublicationOnConcurrentEditOrConflict(string kind)
    {
        Change(_project, "five", "staged");
        Git(_project, "add", "shared.txt");
        Change(_project, "eight", "working");
        var before = Main;
        await using var tasks = Merging(step =>
        {
            if (step == "move")
            {
                if (kind == "working") Change(_project, "nine", "newer");
                if (kind == "index") Git(_project, "add", "shared.txt");
            }
            return Task.CompletedTask;
        });
        tasks.Start();
        var (id, run) = await BesideAsync(tasks);
        if (kind == "ref-lock") Write(_project, ".git/refs/heads/main.lock", "another writer");
        var other = Path.Combine(_root.FullName, "other.txt");
        if (kind == "hardlink")
        {
            using var link = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/H", other, Path.Combine(_project, "shared.txt")])
                { CreateNoWindow = true, RedirectStandardOutput = true })!;
            await link.WaitForExitAsync();
            Assert.Equal(0, link.ExitCode);
        }
        Change(run.Folder, kind switch { "conflict" => "eight", "staged-conflict" => "five", _ => "two" }, "task");
        Write(run.Folder, "added.txt", "new\n");
        Commit(run.Folder, "Speech", "shared.txt", "added.txt");
        var index = Git(_project, "show", ":shared.txt");
        var work = ReadFile(_project, "shared.txt");
        End(run);
        var held = await MergeAsync(tasks, id, MergeState.Waiting, MergeNeed.Folder);
        Assert.Contains("shared.txt", held.Text);
        Assert.Equal(before, Main);
        Assert.Equal(kind == "index" ? work.Trim() : index, Git(_project, "show", ":shared.txt"));
        Assert.Equal(kind == "working" ? work.Replace("nine", "newer") : work, ReadFile(_project, "shared.txt"));
        Assert.False(File.Exists(Path.Combine(_project, "added.txt")));
        Assert.False(Directory.Exists(Path.Combine(_project, ".git", "skyreach-local-landing")));
        if (kind == "ref-lock") Assert.Equal("another writer", ReadFile(_project, ".git/refs/heads/main.lock"));
        if (kind == "hardlink") Assert.Equal(work, File.ReadAllText(other));
    }
}
