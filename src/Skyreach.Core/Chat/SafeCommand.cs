using System.Text;
using System.Text.RegularExpressions;
using static Skyreach.Core.Localization.Localizer;

namespace Skyreach.Core.Chat;

/// <summary>Why a command of a task was left to the user. <see cref="None"/> when nothing speaks against it.</summary>
internal enum CommandConcern
{
    None, Unclear, Unknown, Outside, Publishing, Payment, Deleting, Secrets, Administrator, System, Installing, Code, GitSetup, ReadOnlyTask,
    Refused, RefusedBefore, MemoryLost, Risk, NotAsked, Unavailable, Changed, AdminConsent, AccessConsent, McpConsent, AppConsent
}

/// <summary>
/// The local half of the automatic approval. The assessment of the main chat can be talked into something, so this never relies on it.
/// Every part must be understood. Deletion additionally requires live evidence that this turn of the task made what goes.
/// See "Automatic approval of task commands" in docs/development.md.
/// </summary>
/// <param name="Operations">What it runs, such as "git status". Never an argument, so it can be logged.</param>
/// <param name="Script">What the shell runs.</param>
internal sealed partial record SafeCommand(CommandConcern Concern, IReadOnlyList<string> Operations, string Script = "")
{
    // No reason, unknown fields, MCP inputs or credentials are sent to the guardian.
    internal static bool Sensitive(CodexCommandReview request)
    {
        var cmd = request.Data.Str("command");
        return Secret().IsMatch(WithoutLookalikes(cmd)) || Secret().IsMatch(request.Data.Str("cwd")) || Credential().IsMatch(cmd);
    }

    private const int Longest = 2000;
    private static readonly string[] Shells =
    [
        .. LocalTestOperation.Shells,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\pwsh.exe")
    ];

    public bool UsesGit => Operations.Any(o => o.StartsWith("git ", StringComparison.Ordinal));
    public bool Commits => Operations.Contains("git commit");
    private bool Writes => Operations.Any(o => o is "git add" or "git commit" or "new-item");

    /// <param name="folder">Where the task works.</param>
    public static SafeCommand Check(CodexCommandReview request, string folder, bool readOnly = false)
    {
        var data = request.Data;
        var command = data.Str("command");
        SafeCommand No(CommandConcern concern) => new(Named(command) ?? concern, Mentioned(command));
        try
        {
            if (!OperatingSystem.IsWindows() || !request.CanAsk || command.Length > 2 * LongestCleanup || !LocalTestOperation.HasOnlyKnownFields(data)
                || new[] { "approvalId", "proposedNetworkPolicyAmendments" }.Any(f => data.Prop(f).ValueKind is not (JsonNull or JsonNone))) return No(CommandConcern.Unclear);
            // Codex names this PC "local". Only the cleanup, which looks at the files itself, takes that for an answer.
            var unnamed = data.Prop("environmentId").ValueKind is JsonNull or JsonNone;
            if (!unnamed && data.Str("environmentId") != "local") return No(CommandConcern.Unclear);
            var cwd = data.Str("cwd");
            if (folder.Length == 0 || !Path.IsPathFullyQualified(folder) || !Path.IsPathFullyQualified(cwd) || !LocalTestOperation.LocalPath(folder)
                || !IsInside(folder, Path.GetFullPath(cwd)) || !Directory.Exists(cwd)) return No(CommandConcern.Outside);
            // Skyreach only ever answers "accept", so an offered rule does not matter.
            var gap = "";
            if (!readOnly && request.Builds != null && Mentioned(command).Contains("remove-item") && ShellScript(command) is { } cleanup)
            {
                var found = Cleanup(cleanup, folder, Path.GetFullPath(cwd), request.Builds);
                if (found.Build != null) return found;
                gap = found.CleanupGap;
            }
            SafeCommand Left(CommandConcern concern) => No(concern) with { CleanupGap = gap };
            if (!unnamed || command.Length > Longest) return Left(CommandConcern.Unclear);
            if (Arguments(command) is not [var shell, .. var rest] || !Shells.Contains(shell, StringComparer.OrdinalIgnoreCase) || !File.Exists(shell)) return Left(CommandConcern.Unclear);
            if (rest is ["-NoProfile", .. var after]) rest = after;
            if (rest is not ["-Command", var script] || Steps(script) is not { Count: > 0 } steps) return Left(CommandConcern.Unclear);

            var place = new Place(Path.GetFullPath(folder), Path.GetFullPath(cwd));
            var operations = new List<string>();
            var (source, addsFolder) = ("", false);
            foreach (var (words, piped) in steps)
            {
                if (words[0].Quoted) return Left(CommandConcern.Unclear);
                // A folder that is added can hold another repository, whose settings the next Git command would use.
                if (addsFolder && words[0].Text.Equals("git", StringComparison.OrdinalIgnoreCase)) return Left(CommandConcern.GitSetup);
                var (concern, operation) = Step(words, piped, source, place, ref addsFolder);
                if (concern != CommandConcern.None) return Left(concern);
                if (!piped) source = operation;
                operations.Add(operation);
            }
            var harmless = new SafeCommand(CommandConcern.None, operations.Distinct().ToList(), script);
            return readOnly && harmless.Writes ? harmless with { Concern = CommandConcern.ReadOnlyTask } : harmless;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return No(CommandConcern.Unclear);
        }
    }

    private const System.Text.Json.JsonValueKind JsonNull = System.Text.Json.JsonValueKind.Null, JsonNone = System.Text.Json.JsonValueKind.Undefined;

    // Reading the command

    /// <summary>Codex shows the arguments of the shell quoted like for a POSIX shell. Null when they are not complete.</summary>
    internal static List<string>? Arguments(string command)
    {
        var all = new List<string>();
        StringBuilder? word = null;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (c is '\'' or '"')
            {
                word ??= new();
                for (i++; ; i++)
                {
                    if (i >= command.Length) return null;
                    if (command[i] == c) break;
                    if (c == '"' && command[i] == '\\' && i + 1 < command.Length && command[i + 1] is '"' or '\\' or '$' or '`') i++;
                    word.Append(command[i]);
                }
            }
            else if (c == ' ')
            {
                if (word != null) all.Add(word.ToString());
                word = null;
            }
            else if (c == '\\' || char.IsControl(c)) return null;
            else (word ??= new()).Append(c);
        }
        if (word != null) all.Add(word.ToString());
        return all;
    }

    private readonly record struct Word(string Text, bool Quoted);

    /// <summary>
    /// The commands of a PowerShell script that has only plain words. Null for anything that PowerShell could read in another way: variables, blocks,
    /// redirection, lists, escapes, quotes inside a word, and arguments that Windows PowerShell hands to a program as several ones.
    /// </summary>
    private static List<(List<Word> Words, bool Piped)>? Steps(string script)
    {
        var steps = new List<(List<Word> Words, bool Piped)>();
        var words = new List<Word>();
        var piped = false;
        bool End(bool pipe, bool needed)
        {
            if (words.Count == 0 && (needed || piped || pipe)) return false;
            if (words.Count > 0) steps.Add((words, piped));
            (words, piped) = ([], pipe);
            return true;
        }
        for (var i = 0; i < script.Length;)
        {
            var c = script[i];
            var next = i + 1 < script.Length ? script[i + 1] : '\0';
            if (c == ' ') i++;
            else if (c is '\r' or '\n' or ';')
            {
                if (!End(false, false)) return null;
                i++;
            }
            else if (c == '&' && next == '&' || c == '|' && next == '|')
            {
                if (!End(false, true)) return null;
                i += 2;
            }
            else if (c == '|')
            {
                if (!End(true, true)) return null;
                i++;
            }
            else if (c is '\'' or '"')
            {
                var end = script.IndexOf(c, i + 1);
                if (end < 0) return null;
                var text = script[(i + 1)..end];
                if (text.Length == 0 || text.EndsWith('\\') || text.Contains('"') || c == '"' && text.AsSpan().ContainsAny('$', '`') || !text.All(IsPlain)) return null;
                words.Add(new(text, true));
                i = end + 1;
                if (i < script.Length && script[i] is not (' ' or ';' or '|' or '&' or '\r' or '\n')) return null;
            }
            else
            {
                var start = i;
                while (i < script.Length && (IsLetter(script[i]) || "_-./\\:=~^%".Contains(script[i]))) i++;
                if (i == start || i < script.Length && script[i] is not (' ' or ';' or '|' or '&' or '\r' or '\n')) return null;
                var text = script[start..i];
                if (text.EndsWith('\\') || text == "--%") return null;
                words.Add(new(text, false));
            }
        }
        return End(false, false) ? steps : null;
    }

    // Some letters show nothing. PowerShell also takes typographic quotes and dashes for plain ones, so other signs are left out.
    private static bool IsLetter(char c) => char.IsAsciiLetterOrDigit(c) || c > 127 && char.IsLetterOrDigit(c) && c is not ('\u3164' or '\u115F' or '\u1160' or '\uFFA0');
    private static bool IsPlain(char c) => c is >= ' ' and <= '~' || IsLetter(c) || "，。：；、！？（）《》".Contains(c);

    // What each command may do

    private enum Kind { Path, Number, Text }
    private sealed record Cmdlet(string[] Names, string Switches, string Paths = "", string Numbers = "", string Texts = "", Kind[]? Positions = null, bool Filters = false, bool NeedsPath = false);
    private static readonly Cmdlet[] Cmdlets =
    [
        new(["get-childitem", "gci", "ls", "dir"], "force recurse file directory name hidden", "path literalpath", "depth", "filter", [Kind.Path]),
        new(["get-content", "gc", "cat", "type"], "raw", "path literalpath", "totalcount head first tail last", "encoding", [Kind.Path], NeedsPath: true),
        new(["get-item", "gi"], "force", "path literalpath", Positions: [Kind.Path], NeedsPath: true),
        new(["test-path"], "", "path literalpath", Texts: "pathtype", Positions: [Kind.Path], NeedsPath: true),
        new(["resolve-path"], "relative", "path literalpath", Positions: [Kind.Path], NeedsPath: true),
        new(["get-filehash"], "", "path literalpath", Texts: "algorithm", Positions: [Kind.Path], NeedsPath: true),
        new(["get-location", "gl", "pwd"], ""),
        new(["write-output", "echo", "write"], "", Positions: [Kind.Text, Kind.Text, Kind.Text, Kind.Text, Kind.Text, Kind.Text, Kind.Text, Kind.Text]),
        new(["select-string", "sls"], "simplematch casesensitive list quiet allmatches", "path literalpath", "context", "pattern", [Kind.Text, Kind.Path], Filters: true),
        new(["select-object", "select"], "unique", Numbers: "first last skip", Filters: true),
        new(["sort-object", "sort"], "unique descending", Filters: true),
        new(["measure-object", "measure"], "line word character", Filters: true),
        // Only a folder. A new file could replace one.
        new(["new-item", "ni"], "force", "path", Texts: "itemtype type", Positions: [Kind.Path], NeedsPath: true),
        new(["mkdir", "md"], "force", "path", Positions: [Kind.Path], NeedsPath: true)
    ];

    private readonly record struct Place(string Folder, string Current)
    {
        /// <summary>Also readable, because this turn of the task made it.</summary>
        public Func<string, bool>? Owns { get; init; }

        /// <summary>One path without wildcards, streams, other drives or links, in the task's folder.</summary>
        public CommandConcern Path(string text)
        {
            if (Secret().IsMatch(text)) return CommandConcern.Secrets;
            if (text.StartsWith('-') || text.AsSpan().ContainsAny("*?[]<>|\"~%") || text.LastIndexOf(':') is var colon && colon >= 0 && !(colon == 1 && text.Length > 2 && text[2] is '\\' or '/')
                || text.Split('\\', '/').Any(p => p is not ("." or "..") && (p.EndsWith('.') || p.EndsWith(' ')))) return CommandConcern.Unclear;
            var full = global::System.IO.Path.GetFullPath(text, Current);
            return IsInside(Folder, full) || Owns?.Invoke(full) == true ? CommandConcern.None : CommandConcern.Outside;
        }
    }

    /// <summary>Also false when a link on the way could lead somewhere else.</summary>
    private static bool IsInside(string folder, string path)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        path = Path.TrimEndingDirectorySeparator(path);
        for (var part = path; part is { Length: > 0 }; part = Path.GetDirectoryName(part))
        {
            if (part.Equals(folder, StringComparison.OrdinalIgnoreCase)) return true;
            if ((File.Exists(part) || Directory.Exists(part)) && File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint)) return false;
        }
        return false;
    }

    private static (CommandConcern Concern, string Operation) Step(List<Word> words, bool piped, string source, Place place, ref bool addsFolder)
    {
        var name = words[0].Text.ToLowerInvariant();
        var rest = words.Skip(1).ToList();
        if (name == "git") return piped ? (CommandConcern.Unclear, "") : Git(rest, place, ref addsFolder);
        if (name == "rg") return (piped ? CommandConcern.Unclear : Ripgrep(rest, place), "rg");
        if (Cmdlets.FirstOrDefault(c => c.Names.Contains(name)) is not { } cmdlet) return (CommandConcern.Unknown, "");
        name = cmdlet.Names[0] == "mkdir" ? "new-item" : cmdlet.Names[0];
        if (piped && !cmdlet.Filters) return (CommandConcern.Unclear, name);
        var (at, hasPath, hasPattern, type) = (0, false, false, "");
        for (var i = 0; i < rest.Count; i++)
        {
            Kind kind;
            var word = rest[i];
            if (!word.Quoted && word.Text.StartsWith('-'))
            {
                var option = word.Text[1..].ToLowerInvariant();
                if (Has(cmdlet.Switches, option)) continue;
                if (Has(cmdlet.Paths, option)) kind = Kind.Path;
                else if (Has(cmdlet.Numbers, option)) kind = Kind.Number;
                else if (Has(cmdlet.Texts, option)) kind = Kind.Text;
                else return (CommandConcern.Unknown, name);
                if (++i == rest.Count) return (CommandConcern.Unclear, name);
                word = rest[i];
                if (option is "itemtype" or "type") type = word.Text;
                hasPattern |= option == "pattern";
            }
            else
            {
                // With -Pattern, the first plain word is the path.
                if (name == "select-string" && hasPattern && at == 0) at = 1;
                if (cmdlet.Positions is not { } positions || at >= positions.Length) return (CommandConcern.Unknown, name);
                kind = positions[at++];
            }
            if (!word.Quoted && word.Text.StartsWith('-')) return (CommandConcern.Unclear, name);
            if (kind == Kind.Number && !Number().IsMatch(word.Text)) return (CommandConcern.Unclear, name);
            if (kind == Kind.Text && Secret().IsMatch(word.Text)) return (CommandConcern.Secrets, name);
            if (kind != Kind.Path) continue;
            // Whether there is a repository is no secret, only what is in it.
            var path = name == "test-path" && (word.Text == ".git" || word.Text.EndsWith(@"\.git", StringComparison.Ordinal) || word.Text.EndsWith("/.git", StringComparison.Ordinal)) ? word.Text[..^4] + "git" : word.Text;
            if (place.Path(path) is not CommandConcern.None and var concern) return (concern, name);
            hasPath = true;
        }
        if (cmdlet.NeedsPath && !hasPath || cmdlet.Names[0] == "new-item" && !type.Equals("directory", StringComparison.OrdinalIgnoreCase)) return (CommandConcern.Unknown, name);
        // Entries of a folder that go into Select-String are read as files, whatever they are.
        if (cmdlet.Filters && (piped ? hasPath || name == "select-string" && !(source is "rg" or "get-content" or "write-output" || source.StartsWith("git ", StringComparison.Ordinal))
            : name != "select-string" || !hasPath)) return (CommandConcern.Unclear, name);
        return (CommandConcern.None, name);

        static bool Has(string names, string option) => option.Length > 0 && names.Split(' ').Contains(option);
    }

    // --pre and --hostname-bin start a program, and --hidden, --no-ignore and -u read what is kept out on purpose.
    private static CommandConcern Ripgrep(List<Word> words, Place place)
    {
        var (needsPattern, options) = (true, true);
        for (var i = 0; i < words.Count; i++)
        {
            var text = words[i].Text;
            if (Secret().IsMatch(text)) return CommandConcern.Secrets;
            if (options && text == "--") options = false;
            else if (options && text.StartsWith('-'))
            {
                if (text == "--files") needsPattern = false;
                else if (RipgrepValue().IsMatch(text))
                {
                    if (++i == words.Count || Secret().IsMatch(words[i].Text)) return i == words.Count ? CommandConcern.Unclear : CommandConcern.Secrets;
                    if (text is "-e" or "--regexp") needsPattern = false;
                }
                else if (!RipgrepSwitch().IsMatch(text)) return CommandConcern.Unknown;
            }
            else if (needsPattern) needsPattern = false;
            else if (place.Path(text) is not CommandConcern.None and var concern) return concern;
        }
        return needsPattern ? CommandConcern.Unclear : CommandConcern.None;
    }

    private const string Shows = "--stat --shortstat --numstat --name-only --name-status --oneline --cached --staged --no-color --graph --all --decorate --patch -p -s --no-patch --summary --check --no-renames --merges --no-merges --first-parent --reverse -w --follow --abbrev-commit --no-ext-diff --no-textconv";
    // --output writes a file, --no-index leaves the repository, and --ext-diff and --textconv start programs.
    private static readonly Dictionary<string, string> GitOptions = new()
    {
        ["status"] = "--short -s -sb --porcelain --porcelain=v1 --porcelain=v2 --branch -b --untracked-files=no --untracked-files=all --untracked-files=normal --ignored",
        ["log"] = Shows, ["diff"] = Shows, ["show"] = Shows, ["merge-base"] = "--all --is-ancestor", ["rev-list"] = "--count --all --merges --no-merges --first-parent",
        ["rev-parse"] = "--show-toplevel --abbrev-ref --short --verify --is-inside-work-tree --git-dir --git-common-dir -q --quiet",
        ["ls-files"] = "--others --exclude-standard --modified --cached --deleted --stage -o -m -c -d -s --error-unmatch",
        ["branch"] = "--show-current --list -a --all -r -v -vv --verbose --merged --no-merged", ["describe"] = "--tags --always --long --all",
        ["cat-file"] = "-t -s -p -e", ["grep"] = "-n -i -l -c -w -F -E -I", ["stash"] = "", ["worktree"] = "--porcelain",
        ["add"] = "-A --all -u --update -N --intent-to-add", ["commit"] = "-a --all -q --quiet"
    };

    private static (CommandConcern Concern, string Operation) Git(List<Word> words, Place place, ref bool addsFolder)
    {
        if (words is [{ Text: "--no-pager" }, .. var others]) words = others;
        if (words is not [{ Quoted: false } first, .. var rest] || !GitOptions.TryGetValue(first.Text, out var allowed)) return (CommandConcern.Unknown, "");
        var (name, options, message, plain) = (first.Text, true, false, 0);
        var operation = "git " + name;
        for (var i = 0; i < rest.Count; i++)
        {
            var text = rest[i].Text;
            if (options && text == "--") { options = false; continue; }
            if (options && name == "commit" && text is "-m" or "-am" or "--message")
            {
                if (name != "commit" || ++i == rest.Count || rest[i].Text.StartsWith('-')) return (CommandConcern.Unclear, operation);
                message = true;
                continue;
            }
            if (Secret().IsMatch(text)) return (CommandConcern.Secrets, operation);
            if (options && text.StartsWith('-'))
            {
                if (allowed.Split(' ').Contains(text))
                {
                    addsFolder |= name == "add" && text is "-A" or "--all";
                    continue;
                }
                if (name is not ("log" or "diff" or "show" or "rev-list")) return (CommandConcern.Unknown, operation);
                if (text == "-n" && i + 1 < rest.Count && Number().IsMatch(rest[i + 1].Text)) i++;
                else if (!GitValue().IsMatch(text)) return (CommandConcern.Unknown, operation);
                continue;
            }
            plain++;
            if (name is "stash" or "worktree" ? plain > 1 || text != "list" : name is "branch") return (CommandConcern.Unknown, operation);
            if (name is "stash" or "worktree" || name == "grep" && plain == 1) continue;
            var isRevision = options && name is not ("add" or "commit" or "status" or "ls-files" or "grep") && Revision().IsMatch(text) && !text.Split('/', ':').Contains("..");
            if (!isRevision && place.Path(text) is not CommandConcern.None and var concern) return (concern, operation);
            addsFolder |= name == "add" && !File.Exists(Path.GetFullPath(text, place.Current));
        }
        return (name == "commit" && !message || name is "stash" or "worktree" && plain == 0 ? CommandConcern.Unknown : CommandConcern.None, operation);
    }

    // What Git would start by itself

    /// <summary>Hooks, filters and other programs that a repository can make even "git status" run. A task can have written them.</summary>
    /// <param name="top">The checkout that the task works in, which can be above its folder.</param>
    public async Task<CommandConcern> GitConcernAsync(string folder, string? top, string current, CancellationToken token)
    {
        if (!UsesGit) return CommandConcern.None;
        var config = await RepoWorktrees.GitAsync(current, token, "config", "--list", "-z");
        if (config.Code != 0 || config.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(Starts)) return CommandConcern.GitSetup;
        var where = await RepoWorktrees.GitAsync(current, token, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-path", "hooks");
        if (where.Code != 0 || where.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is not [var shown, var hooks]) return CommandConcern.GitSetup;
        shown = Path.GetFullPath(shown);
        if (!IsInside(folder, shown) && !shown.Equals(top == null ? null : Path.GetFullPath(top), StringComparison.OrdinalIgnoreCase)) return CommandConcern.Outside;
        string[] run = Commits ? ["post-index-change", "pre-commit", "prepare-commit-msg", "commit-msg", "post-commit", "reference-transaction", "pre-auto-gc"] : ["post-index-change"];
        if (Directory.Exists(hooks) && Directory.EnumerateFiles(hooks).Any(f => !f.EndsWith(".sample", StringComparison.OrdinalIgnoreCase)
            && run.Contains(Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase))) return CommandConcern.GitSetup;
        // Git looks into a repository inside this one with the settings of that one.
        var index = await RepoWorktrees.GitAsync(current, token, "ls-files", "--stage", "-z", "--", ":/");
        return index.Code != 0 || index.Output.StartsWith("160000 ", StringComparison.Ordinal) || index.Output.Contains("\0160000 ", StringComparison.Ordinal) ? CommandConcern.GitSetup : CommandConcern.None;
    }

    private static bool Starts(string entry)
    {
        var at = entry.IndexOf('\n');
        var (key, value) = at < 0 ? (entry, "true") : (entry[..at], entry[(at + 1)..].Trim());
        key = key.ToLowerInvariant();
        var isSwitch = value.ToLowerInvariant() is "true" or "false" or "yes" or "no" or "on" or "off" or "1" or "0" or "";
        if (key == "core.fsmonitor") return !isSwitch;
        if (key == "core.pager" || key.StartsWith("pager.", StringComparison.Ordinal)) return !isSwitch && value is not ("less" or "cat" or "delta");
        if (key.StartsWith("filter.lfs.", StringComparison.Ordinal)) return key is not "filter.lfs.required" && !LargeFiles().IsMatch(value);
        // Part of Git for Windows.
        if (key == "diff.astextplain.textconv") return value != "astextplain";
        return Program().IsMatch(key);
    }

    // Reasons

    /// <summary>The operations of the list that a command names somewhere, however it is written. For what the user refused.</summary>
    public static string[] Mentioned(string command)
    {
        var words = WordOf().Matches(command).Select(m => m.Value.ToLowerInvariant()).ToHashSet();
        return Cmdlets.Where(c => c.Names.Any(words.Contains)).Select(c => c.Names[0] == "mkdir" ? "new-item" : c.Names[0])
            .Concat(words.Overlaps(["remove-item", "rm", "del", "erase", "rd", "rmdir", "ri"]) ? ["remove-item"] : [])
            .Concat(words.Contains("rg") ? ["rg"] : []).Concat(words.Contains("git") ? GitOptions.Keys.Where(words.Contains).Select(k => "git " + k) : []).Distinct().ToArray();
    }

    private static CommandConcern? Named(string command) => Reasons.Where(r => r.Pattern.IsMatch(WithoutLookalikes(command))).Select(r => (CommandConcern?)r.Concern).FirstOrDefault();

    private static readonly (Regex Pattern, CommandConcern Concern)[] Reasons =
    [
        (Of(@"\b(runas|sudo|gsudo|takeown|icacls)\b"), CommandConcern.Administrator),
        (Of(@"-e(nc|c|ncodedcommand)\b|frombase64|\b(invoke-expression|iex)\b"), CommandConcern.Unclear),
        (Of(@"\b(stripe|paypal|purchase|payments?|billing)\b"), CommandConcern.Payment),
        (Of(@"\bgit\b.*\b(push|send-email)\b|\b(gh|glab|publish|curl|wget|iwr|irm|invoke-webrequest|invoke-restmethod|send-mailmessage|scp|sftp|ftp|ssh|rsync|az|aws|gcloud|kubectl|terraform|vercel|netlify)\b|\b(docker|nuget)\s+push\b"), CommandConcern.Publishing),
        (Secret(), CommandConcern.Secrets),
        (Of(@"\b(install|add-package|install-module|install-package|winget|choco|scoop|msiexec|pip|restore)\b|\bnpm\s+(i|ci)\b"), CommandConcern.Installing),
        (Of(@"\b(reg|regedit|netsh|schtasks|sc|setx|bcdedit|shutdown|restart-computer|stop-process|taskkill|(set|stop|start|new|restart)-service|set-itemproperty|new-itemproperty|set-executionpolicy|(set|add)-mppreference|\w+-netfirewall\w*)\b|\bhk(lm|cu|cr):|\bhkey_"), CommandConcern.System),
        (Of(@"\b(remove-item|rm|del|erase|rd|rmdir|ri|clear-content|set-content|add-content|out-file|move-item|mv|copy-item|cp|format-volume|diskpart)\b|\bgit\b.*\b(clean|reset|checkout|switch|rebase|rm|filter-branch)\b|\bgit\b.*\s(--amend|--force)\b|\bgit\b.*\bbranch\s+-d|>"), CommandConcern.Deleting),
        (Of(@"\b(python3?|py|node|deno|dotnet|cargo|go|npm|npx|pnpm|yarn|bun|java|mvn|gradlew?|msbuild|make|cmake|bash|wsl|cmd|start-process|start)\b(?!-)|\.(ps1|bat|cmd|sh|py|js|vbs|dll)\b|(?<!pwsh|powershell)\.exe\b"), CommandConcern.Code)
    ];

    public static string Explain(CommandConcern concern) => concern switch
    {
        CommandConcern.AdminConsent => T("Only you can approve administrator rights for this start."),
        CommandConcern.AccessConsent => T("Only you can grant access to a specific local target."),
        CommandConcern.McpConsent => T("This MCP action requires your explicit local consent. The main chat cannot approve its own request."),
        CommandConcern.AppConsent => T("This change requires your explicit confirmation in the main chat."),
        CommandConcern.Unknown => T("The command or one of its options is not on the list of harmless ones."),
        CommandConcern.Outside => T("It reaches outside the folder of the task."),
        CommandConcern.Publishing => T("It publishes, sends or loads something over the network."),
        CommandConcern.Payment => T("It is about a payment."),
        CommandConcern.Deleting => T("It can delete, overwrite or undo something."),
        CommandConcern.Secrets => T("It is about passwords, keys or other secrets."),
        CommandConcern.Administrator => T("It asks for administrator rights or changes permissions."),
        CommandConcern.System => T("It changes the system or its settings."),
        CommandConcern.Installing => T("It installs software."),
        CommandConcern.Code => T("It runs a program or project code that the command does not show."),
        CommandConcern.GitSetup => T("Git would run hooks, filters or a repository inside this one, or its settings could not be checked."),
        CommandConcern.ReadOnlyTask => T("The task is only meant to read."),
        CommandConcern.Refused => T("You refused a command of this task or a similar one in this project."),
        CommandConcern.RefusedBefore => T("The main chat has already advised against a similar command of this task."),
        CommandConcern.MemoryLost => T("Skyreach cannot read or save which commands you refused."),
        CommandConcern.Risk => T("The main chat does not see it as clearly low risk."),
        CommandConcern.NotAsked => T("The main chat is not sure that it belongs to what you asked for."),
        CommandConcern.Unavailable => T("The main chat could not assess it in time. It has to run on Codex and be free."),
        CommandConcern.Changed => T("The request, the task or the setting changed during the check."),
        _ => T("The command cannot be read completely.")
    };

    private static Regex Of(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"(^|[\\/:\s'""])\.(env|ssh|aws|azure|gnupg|kube|docker|netrc|npmrc|pypirc|git|git-credentials|codex|claude)([.\\/\s'""]|$)|secret|credential|passw|(api|private|access|account|signing)[ _-]?key|(^|[^a-z])tokens?([^a-z]|$)|(access|auth|refresh|bearer)[_-]?token|id_(rsa|dsa|ecdsa|ed25519)|\.(pem|pfx|p12|key|kdbx|ppk|jks|keystore)\b|auth\.json|appsettings|密码|口令|密钥", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Secret();
    [GeneratedRegex(@"(?i)\b(bearer|authorization|cookie|passwd|pwd\s*[:=]|[a-z]+://[^\s/]+@|gh[pousr]_|github_pat_|sk-[a-z0-9-]{10}|AKIA[A-Z0-9]{16}|-encodedcommand\b)|\b[A-Za-z0-9+/=_-]{48,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Credential();
    [GeneratedRegex(@"\A[0-9]{1,6}\z")] private static partial Regex Number();
    [GeneratedRegex(@"\A(-[nilcwFSsoNHv]+|--(line-number|ignore-case|files-with-matches|count|word-regexp|fixed-strings|smart-case|only-matching|no-heading|heading|invert-match|multiline))\z")] private static partial Regex RipgrepSwitch();
    [GeneratedRegex(@"\A(-[gtTABCme]|--(glob|type|type-not|after-context|before-context|context|max-count|regexp))\z")] private static partial Regex RipgrepValue();
    [GeneratedRegex(@"\A(-[0-9]{1,5}|-n[0-9]{1,5}|-U[0-9]{1,3}|--(max-count|skip|unified)=[0-9]{1,5}|--(format|pretty|since|until|after|before|author|grep)=.+)\z")] private static partial Regex GitValue();
    [GeneratedRegex(@"\A[\p{L}\p{N}_][\p{L}\p{N}_/.-]*([~^][0-9]*|\^\{(tree|commit)\})*(\.{2,3}[\p{L}\p{N}_][\p{L}\p{N}_/.-]*([~^][0-9]*)*)?(:[\p{L}\p{N}_.][\p{L}\p{N}_/. -]*)?\z")] private static partial Regex Revision();
    [GeneratedRegex(@"\Agit-lfs (clean|smudge)( --skip)? -- %f\z|\Agit-lfs filter-process( --skip)?\z")] private static partial Regex LargeFiles();
    [GeneratedRegex(@"\A(core\.worktree|diff\.external|diff\..*\.(command|textconv)|filter\..*\.(clean|smudge|process)|gpg\.(.*\.)?program|gpg\.ssh\.defaultkeycommand|hook\..*|gc\.recentobjectshook|extensions\.partialclone|remote\..*\.(promisor|uploadpack|vcs))\z")] private static partial Regex Program();
    [GeneratedRegex(@"[A-Za-z][A-Za-z-]*")] private static partial Regex WordOf();
}
