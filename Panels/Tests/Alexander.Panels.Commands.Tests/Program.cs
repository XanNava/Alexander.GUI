using System.Diagnostics;
using System.Text.Json;

using Alexander.Panel.Git;
using Alexander.Panels.Commands;
using Alexander.Services.Contracts;

namespace Alexander.Panels.Commands.Tests;

internal static class Program {
	private static int passed;
	private static int failed;

	private static void Check(string name, bool condition, string? detail = null) {
		if (condition) {
			passed++;
			return;
		}

		failed++;
		Console.WriteLine($"FAIL  {name}{(detail is null ? "" : "  -> " + detail)}");
	}

	private static async Task<int> Main(string[] arguments) {
		var gitDll = arguments.Length > 0 ? arguments[0] : null;
		var work = Path.Combine(Path.GetTempPath(), "alexander-panel-tests-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(work);

		try {
			ParsingParity();
			await DispatchAndLog(work);
			await SecretsNeverLogged(work);
			await GuiCommands(work);
			await FileLogBehaviour(work);
			GitRepoReading(work);
			await GitCommandsRun(work);
			Fingerprints(work);
			PackageLayouts(work);
			LogTailing(work);
			await Building(work);
			await LoadingCommandApps(work, gitDll);
			await ServiceLayerFace(work);

			if (gitDll is not null) {
				await ExeMode(work, gitDll);
			} else {
				Console.WriteLine("(exe mode skipped: no path to Alexander.Panel.Git.dll given)");
			}
		}
		finally {
			try {
				Directory.Delete(work, true);
			}
			catch (IOException) {
			}
		}

		Console.WriteLine($"{passed} passed, {failed} failed.");
		return failed == 0 ? 0 : 1;
	}

	private sealed class SampleApp : PanelCommandApp {
		public override string Name => "sample";

		public override string Description => "A panel for the tests.";

		public int Calls;

		protected override void Define(PanelCommandBuilder commands) {
			commands
				.Run("echo", "Prints --text.", (context, _) => {
					var text = context.Required("--text");
					Calls++;
					return Task.FromResult(PanelCommandResult.Ok(text));
				}, PanelFlag.Value("--text", "What to print."))
				.Run("count", "Adds --by.", (context, _) => Task.FromResult(PanelCommandResult.Ok((context.Int("--by", 1) + 1).ToString())),
					PanelFlag.Value("--by", "A number."))
				.Run("boom", "Always throws.", (_, _) => throw new InvalidOperationException("it broke"))
				.Run("slow", "Waits to be cancelled.", async (_, token) => {
					await Task.Delay(Timeout.Infinite, token);
					return PanelCommandResult.Ok();
				})
				.Run("login", "Takes a secret.", (_, _) => Task.FromResult(PanelCommandResult.Ok("in")),
					PanelFlag.Value("--api-key", "A key."),
					PanelFlag.Value("--password", "A password."),
					PanelFlag.Value("--api-key-env", "A variable's name."),
					PanelFlag.Value("--user", "A name."))
				.Run("group add", "A two-word command.", (_, _) => Task.FromResult(PanelCommandResult.Ok("added")),
					PanelFlag.Value("--name", "A name."),
					PanelFlag.Switch("--force", "Whatever."))
				.Gui("viewport", "Moves the window's viewport.",
					PanelFlag.Value("--row", "First row."),
					PanelFlag.Value("--table", "Which table."));
		}
	}

	private static void ParsingParity() {
		var samples = new[] {
			"echo --text hello",
			"echo --text=hello",
			"echo --text \"hello world\"",
			"group add --name x --force",
			"group add --force --name x",
			"count",
			"echo --text ''",
			"viewport --row 5 --table Customers"
		};

		foreach (var line in samples) {
			var fromText = ParsedCommand.From(line);
			var tokens = Tokens(line);
			var fromArguments = ArgumentLine.Parse(tokens);

			var same = fromText.Text == fromArguments.Text
				&& fromText.Flags.Count == fromArguments.Flags.Count
				&& fromText.Flags.All(pair => fromArguments.Flags.TryGetValue(pair.Key, out var value) && value == pair.Value)
				&& fromText.BareFlags.SetEquals(fromArguments.BareFlags);

			Check($"argument parse matches text parse: {line}", same);
		}

		Check("a stray word after flags is refused", Throws(() => ArgumentLine.Parse(["echo", "--text", "a", "b"])));
		Check("a duplicate flag is refused", Throws(() => ArgumentLine.Parse(["echo", "--text", "a", "--text", "b"])));
		Check("a bare '--' is refused", Throws(() => ArgumentLine.Parse(["echo", "--"])));
	}

	private static List<string> Tokens(string line) {
		var tokens = new List<string>();
		var current = new System.Text.StringBuilder();
		var quote = '\0';
		var has = false;

		foreach (var character in line) {
			if (quote != '\0') {
				if (character == quote) {
					quote = '\0';
				} else {
					current.Append(character);
				}
			} else if (character is '"' or '\'') {
				quote = character;
				has = true;
			} else if (char.IsWhiteSpace(character)) {
				if (has) {
					tokens.Add(current.ToString());
					current.Clear();
					has = false;
				}
			} else {
				current.Append(character);
				has = true;
			}
		}

		if (has) {
			tokens.Add(current.ToString());
		}

		return tokens;
	}

	private static bool Throws(Action action) {
		try {
			action();
			return false;
		}
		catch (CommandValidationException) {
			return true;
		}
	}

	private static async Task DispatchAndLog(string work) {
		var memory = new MemoryActionLog();
		var app = new SampleApp();
		app.Use(memory, null);
		var raised = new List<PanelActionRecord>();
		app.Logged += raised.Add;

		var ok = await app.RunAsync("echo --text \"hello there\"", CommandOrigin.Gui);
		Check("a run command succeeds", ok.Succeeded && ok.Text == "hello there" && ok.ExitCode == 0);

		var unknown = await app.RunAsync("nope", CommandOrigin.Terminal);
		Check("an unknown command is rejected", unknown.Outcome == ActionOutcome.Rejected && unknown.ExitCode == 2 && unknown.Text!.Contains("Unknown command"));

		var badFlag = await app.RunAsync("echo --wrong 1", CommandOrigin.Terminal);
		Check("an unknown flag is rejected with the dispatcher's wording", badFlag.Outcome == ActionOutcome.Rejected && badFlag.Text == "echo does not accept --wrong.");

		var bare = await app.RunAsync("echo --text", CommandOrigin.Terminal);
		Check("a bare flag that needs a value is rejected", bare.Outcome == ActionOutcome.Rejected && bare.Text!.Contains("requires a value"));

		var missing = await app.RunAsync("echo", CommandOrigin.Terminal);
		Check("a missing required value is rejected", missing.Outcome == ActionOutcome.Rejected && missing.Text!.Contains("--text is required"));

		var notNumber = await app.RunAsync("count --by x", CommandOrigin.Terminal);
		Check("a bad number is rejected", notNumber.Outcome == ActionOutcome.Rejected);

		var counted = await app.RunAsync("count --by 41", CommandOrigin.Script);
		Check("a number is read", counted.Text == "42");

		var broken = await app.RunAsync("boom", CommandOrigin.Exe);
		Check("a throwing handler is a failure, not a crash", broken.Outcome == ActionOutcome.Failed && broken.Text == "it broke" && broken.ExitCode == 1);

		var unterminated = await app.RunAsync("echo --text \"open", CommandOrigin.Terminal);
		Check("an unclosed quote is rejected and logged", unterminated.Outcome == ActionOutcome.Rejected);

		var twoWords = await app.RunAsync("GROUP ADD --name x --force", CommandOrigin.Terminal);
		Check("a two-word command is found whatever its case", twoWords.Succeeded && twoWords.Text == "added");

		using var cancel = new CancellationTokenSource(150);
		var cancelled = false;

		try {
			await app.RunAsync("slow", CommandOrigin.Gui, cancel.Token);
		}
		catch (OperationCanceledException) {
			cancelled = true;
		}

		Check("cancellation is passed on", cancelled);

		var records = memory.Records;
		Check("every action was logged, rejected ones too", records.Count == 11, records.Count.ToString());
		Check("the Logged event saw every record", raised.Count == records.Count);
		Check("the origin is recorded", records[0].Origin == CommandOrigin.Gui && records[1].Origin == CommandOrigin.Terminal && records[6].Origin == CommandOrigin.Script && records[7].Origin == CommandOrigin.Exe);
		Check("the command line is recorded as run", records[0].Line == "echo --text=\"hello there\"", records[0].Line);
		Check("outcomes are recorded", records[0].Outcome == ActionOutcome.Ok && records[1].Outcome == ActionOutcome.Rejected && records[7].Outcome == ActionOutcome.Failed);
		Check("a failure's reason is recorded", records[7].Message == "it broke");
		Check("the package version and process are recorded", records[0].Version is { Length: > 0 } && records[0].ProcessId == Environment.ProcessId);
		Check("a cancelled run is logged as failed", records[^1].Command == "slow" && records[^1].Outcome == ActionOutcome.Failed && records[^1].Message == "Cancelled.");
		Check("an output line reads well", ActionLines.Format(records[1]).Contains("-> rejected: Unknown command"));
		Check("a handler ran once per successful call", app.Calls == 1);

		Check("a service layer's commands are listed", app.Commands.Select(command => command.Text).SequenceEqual(["echo", "count", "boom", "slow", "login", "group add", "viewport"]));

		var duplicate = false;

		try {
			new PanelCommandBuilder().Run("a", "x", (_, _) => Task.FromResult(PanelCommandResult.Ok())).Run("A", "y", (_, _) => Task.FromResult(PanelCommandResult.Ok()));
		}
		catch (InvalidOperationException) {
			duplicate = true;
		}

		Check("two commands with one name are refused", duplicate);
		await Task.CompletedTask;
	}

	private static async Task SecretsNeverLogged(string work) {
		var folder = Path.Combine(work, "secret-logs");
		var app = new SampleApp().Use(new FilePanelActionLog(folder), null);

		await app.RunAsync("login --api-key sk-ant-VERYSECRET --password hunter2 --api-key-env MY_KEY --user bob", CommandOrigin.Terminal);
		await app.RunAsync("login --api-key=sk-ant-SECOND --user bob", CommandOrigin.Terminal);
		await app.RunAsync(["login", "--password", "p@ss word", "--user", "bob"], CommandOrigin.Exe);
		await app.RunAsync("login --api-key \"sk-unterminated", CommandOrigin.Terminal);
		await app.RunAsync(["login", "--password", "tok-ARGV", "--bogus"], CommandOrigin.Exe);

		var text = File.ReadAllText(Path.Combine(folder, "sample.jsonl"));
		Check("no secret value reaches the log file", !text.Contains("VERYSECRET") && !text.Contains("hunter2") && !text.Contains("SECOND") && !text.Contains("p@ss") && !text.Contains("unterminated") && !text.Contains("tok-ARGV"), text);
		Check("secret values are replaced by (hidden)", text.Contains("--api-key=(hidden)") && text.Contains("--password=(hidden)"));
		Check("the name of a variable is not a secret", text.Contains("--api-key-env=MY_KEY"));
		Check("other values stay readable", text.Contains("--user=bob"));
	}

	private static async Task GuiCommands(string work) {
		var memory = new MemoryActionLog();
		var app = new SampleApp().Use(memory, null);

		var alone = await app.RunAsync("viewport --row 40 --table Orders", CommandOrigin.Exe);
		Check("a panel-only command with no window is not delivered", alone.Outcome == ActionOutcome.NotDelivered && alone.ExitCode == 3);
		Check("it is logged anyway, as a panel-only command", memory.Records[0].Kind == CommandKind.Gui && memory.Records[0].Outcome == ActionOutcome.NotDelivered);

		GuiCommand? seen = null;

		var channel = new DelegateGuiChannel((command, _) => {
			seen = command;
			return Task.FromResult(new GuiDelivery(true, "moved"));
		});

		app.Use(memory, channel);
		var delivered = await app.RunAsync("viewport --row 40 --table Orders", CommandOrigin.Gui);

		Check("with a window the command is delivered with its reply", delivered.Succeeded && delivered.Text == "moved");
		Check("the window got the panel, command and flags without dashes", seen is { Panel: "sample", Command: "viewport" } && seen.Arguments["row"] == "40" && seen.Arguments["table"] == "Orders");
		Check("a delivered one is logged ok", memory.Records[1].Outcome == ActionOutcome.Ok && memory.Records[1].Kind == CommandKind.Gui);

		var wrong = await app.RunAsync("viewport --colour red", CommandOrigin.Gui);
		Check("panel-only commands validate their flags too", wrong.Outcome == ActionOutcome.Rejected && seen!.Arguments.ContainsKey("row"));
	}

	private static async Task FileLogBehaviour(string work) {
		var folder = Path.Combine(work, "file-logs");
		var log = new FilePanelActionLog(folder);
		var app = new SampleApp().Use(log, null);

		for (var index = 0; index < 5; index++) {
			await app.RunAsync($"echo --text n{index}", CommandOrigin.Gui);
		}

		var lines = File.ReadAllLines(log.PathFor("sample"));
		Check("one JSON line per action", lines.Length == 5 && lines.All(line => JsonDocument.Parse(line).RootElement.GetProperty("panel").GetString() == "sample"));

		var back = FilePanelActionLog.Read(folder, "sample");
		Check("records read back whole", back.Count == 5 && back[2].Line == "echo --text=n2" && back[0].Outcome == ActionOutcome.Ok && back[0].Origin == CommandOrigin.Gui);
		Check("only the last records can be asked for", FilePanelActionLog.Read(folder, "sample", 2).Select(record => record.Line).SequenceEqual(["echo --text=n3", "echo --text=n4"]));

		var busy = Path.Combine(work, "busy-logs");
		var shared = new FilePanelActionLog(busy);

		await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () => {
			var each = new SampleApp().Use(new FilePanelActionLog(busy), null);

			for (var index = 0; index < 60; index++) {
				await each.RunAsync($"echo --text w{worker}-{index}", CommandOrigin.Script);
			}
		})));

		var all = File.ReadAllLines(shared.PathFor("sample"));
		Check("writers at once lose no line and break none", all.Length == 480 && all.All(line => JsonDocument.Parse(line).RootElement.TryGetProperty("line", out _)), all.Length.ToString());

		var small = Path.Combine(work, "small-logs");
		var tiny = new SampleApp().Use(new FilePanelActionLog(small, 2000), null);

		for (var index = 0; index < 40; index++) {
			await tiny.RunAsync($"echo --text roll{index}", CommandOrigin.Gui);
		}

		Check("a full log becomes the .1 file and a new one starts", File.Exists(Path.Combine(small, "sample.1.jsonl")) && new FileInfo(Path.Combine(small, "sample.jsonl")).Length < 2700);
		Check("reading goes across both files in order", FilePanelActionLog.Read(small, "sample", 1000).Last().Line == "echo --text=roll39");

		var blocked = Path.Combine(work, "blocked");
		File.WriteAllText(blocked, "a file where the log folder should be");
		var failing = new FilePanelActionLog(blocked);
		var survivor = new SampleApp().Use(failing, null);
		var stillRuns = await survivor.RunAsync("echo --text fine", CommandOrigin.Gui);
		Check("a log that cannot be written never fails the command", stillRuns.Succeeded && failing.LastError is not null);
	}

	private static string MakeRepo(string work, string name, string head, string? remote, string? refFile = null, string? packed = null) {
		var root = Path.Combine(work, name);
		var git = Path.Combine(root, ".git");
		Directory.CreateDirectory(git);
		File.WriteAllText(Path.Combine(git, "HEAD"), head);

		if (remote is not null) {
			File.WriteAllText(Path.Combine(git, "config"), $"[core]\n\tbare = false\n[remote \"origin\"]\n\turl = {remote}\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n");
		}

		if (refFile is not null) {
			Directory.CreateDirectory(Path.Combine(git, "refs", "heads"));
			File.WriteAllText(Path.Combine(git, "refs", "heads", "main"), refFile);
		}

		if (packed is not null) {
			File.WriteAllText(Path.Combine(git, "packed-refs"), packed);
		}

		Directory.CreateDirectory(Path.Combine(root, "src", "deep"));
		return root;
	}

	private static void GitRepoReading(string work) {
		var normal = MakeRepo(work, "normal", "ref: refs/heads/main\n", "https://github.com/me/Alexander.git", "0123456789abcdef0123456789abcdef01234567\n");
		var found = GitRepo.Find(Path.Combine(normal, "src", "deep"));
		Check("a repository is found from a folder inside it", found is { Name: "Alexander", Branch: "main", Commit: "01234567" } && found.Root == normal && found.Remote == "https://github.com/me/Alexander.git");

		var scp = MakeRepo(work, "scp", "ref: refs/heads/main\n", "git@github.com:me/Other.git");
		Check("an scp-style remote gives the name", GitRepo.Find(scp)?.Name == "Other");

		var detached = MakeRepo(work, "detached", "89abcdef0123456789abcdef0123456789abcdef\n", null);
		Check("a detached HEAD says so and has its commit", GitRepo.Find(detached) is { Branch: "(detached at 89abcdef)", Commit: "89abcdef", Name: "detached" });

		var packed = MakeRepo(work, "packed", "ref: refs/heads/main\n", null, null, "# pack-refs\nfedcba9876543210fedcba9876543210fedcba98 refs/heads/main\n");
		Check("a commit in packed-refs is found", GitRepo.Find(packed)?.Commit == "fedcba98");

		var fresh = MakeRepo(work, "fresh", "ref: refs/heads/main\n", null);
		Check("a repository with no commits has none", GitRepo.Find(fresh) is { Commit: null, Branch: "main" });

		var main = MakeRepo(work, "main", "ref: refs/heads/main\n", "https://github.com/me/Tree.git", "aaaaaaaabbbbbbbbccccccccddddddddeeeeeeee\n");
		var worktreeGit = Path.Combine(main, ".git", "worktrees", "wt");
		Directory.CreateDirectory(worktreeGit);
		File.WriteAllText(Path.Combine(worktreeGit, "HEAD"), "ref: refs/heads/main\n");
		File.WriteAllText(Path.Combine(worktreeGit, "commondir"), "../..\n");
		var worktree = Path.Combine(work, "wt");
		Directory.CreateDirectory(worktree);
		File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {worktreeGit}\n");
		var viaWorktree = GitRepo.Find(worktree);
		Check("a worktree reads its config from the main repository", viaWorktree is { Name: "Tree", Commit: "aaaaaaaa", Branch: "main" } && viaWorktree.Root == worktree);

		var nothing = Path.Combine(work, "nothing", "here");
		Directory.CreateDirectory(nothing);
		Check("a folder outside any repository gives none", GitRepo.Find(nothing) is null);
	}

	private static async Task GitCommandsRun(string work) {
		var memory = new MemoryActionLog();
		var app = new GitCommands().Use(memory, null);
		var normal = Path.Combine(work, "normal");

		var text = await app.RunAsync(["repo", "--path", Path.Combine(normal, "src")], CommandOrigin.Exe);
		Check("git repo prints the repository", text.Succeeded && text.Text!.Contains("Repo: Alexander") && text.Text.Contains("Branch: main") && text.Text.Contains("Commit: 01234567"), text.Text);

		var json = await app.RunAsync(["repo", "--path", normal, "--json"], CommandOrigin.Exe);
		var parsed = JsonDocument.Parse(json.Text!).RootElement;
		Check("git repo --json is JSON", parsed.GetProperty("name").GetString() == "Alexander" && parsed.GetProperty("branch").GetString() == "main");

		var none = await app.RunAsync(["repo", "--path", Path.Combine(work, "nothing")], CommandOrigin.Exe);
		Check("git repo outside a repository fails with a reason", none.Outcome == ActionOutcome.Failed && none.Text!.Contains("No .git folder"));

		var gone = await app.RunAsync(["repo", "--path", Path.Combine(work, "no-such-folder")], CommandOrigin.Exe);
		Check("git repo on a missing folder fails with a reason", gone.Outcome == ActionOutcome.Failed && gone.Text!.Contains("no folder"));

		var show = await app.RunAsync(["show", "--path", normal], CommandOrigin.Exe);
		Check("git show with no window is not delivered", show.Outcome == ActionOutcome.NotDelivered);
		Check("all four were logged", memory.Records.Count == 5 && memory.Records.All(record => record.Panel == "git"));
	}

	private static void Fingerprints(string work) {
		var one = Path.Combine(work, "pkg-one");
		var two = Path.Combine(work, "pkg-two");
		var shared = Path.Combine(work, "shared");

		foreach (var folder in new[] { one, two, shared }) {
			Directory.CreateDirectory(Path.Combine(folder, "sub"));
			File.WriteAllText(Path.Combine(folder, "A.cs"), "class A {}");
			File.WriteAllText(Path.Combine(folder, "sub", "B.xaml"), "<Grid/>");
		}

		var versions = new PackageVersions();
		var sources = new[] { new PackageSource("one", one, [shared]), new PackageSource("two", two, [shared]), new PackageSource("alone", Path.Combine(work, "pkg-three")) };

		Check("a package never loaded is NotLoaded", versions.Check(sources[0]).State == PackageState.NotLoaded);

		versions.Loaded("one", PackageFingerprint.Of(one, [shared]));
		versions.Loaded("two", PackageFingerprint.Of(two, [shared]));
		Check("after loading, every package is current", versions.Check(sources.Take(2)).All(status => status.State == PackageState.Current));
		Check("nothing is pending", versions.Pending(sources.Take(2)).Count == 0);

		var before = PackageFingerprint.Of(one);
		File.SetLastWriteTimeUtc(Path.Combine(one, "A.cs"), DateTime.UtcNow.AddHours(1));
		Check("touching a file without changing it is not a new version", PackageFingerprint.Of(one) == before);

		Directory.CreateDirectory(Path.Combine(one, "obj"));
		File.WriteAllText(Path.Combine(one, "obj", "Generated.cs"), "class G {}");
		Directory.CreateDirectory(Path.Combine(one, "bin"));
		File.WriteAllText(Path.Combine(one, "bin", "x.json"), "{}");
		Check("build output does not count", PackageFingerprint.Of(one) == before);

		File.WriteAllText(Path.Combine(one, "sub", "B.xaml"), "<Grid Background='Red'/>");
		var pending = versions.Pending(sources.Take(2));
		Check("changing one package marks only that package", pending.SequenceEqual(["one"]), string.Join(",", pending));
		Check("the status says what runs and what the sources say", versions.Check(sources[0]) is { State: PackageState.Outdated, Generation: 1 } status && status.Loaded != status.Disk);

		versions.Loaded("one", PackageFingerprint.Of(one, [shared]));
		Check("loading the new version makes it current, generation 2", versions.Check(sources[0]) is { State: PackageState.Current, Generation: 2 });
		Check("the other package's generation did not move", versions.Check(sources[1]) is { State: PackageState.Current, Generation: 1 });

		File.WriteAllText(Path.Combine(shared, "A.cs"), "class A { int changed; }");
		Check("a shared file marks every package that uses it", versions.Pending(sources.Take(2)).OrderBy(id => id).SequenceEqual(["one", "two"]));

		versions.Unloaded("two");
		Check("an unloaded package is NotLoaded again", versions.Check(sources[1]).State == PackageState.NotLoaded);
		Check("a package whose folder is missing still has a fingerprint", PackageFingerprint.Of(sources[2].Folder).Length == 12);
	}

	private static void PackageLayouts(string work) {
		var panels = Path.Combine(work, "panels");

		void Project(string relative, string content = "<Project />") {
			var path = Path.Combine(panels, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllText(path, content);
		}

		Project(@"Alpha\Commands\Alexander.Panel.Alpha.csproj");
		Project(@"Alpha\Gui\Alexander.Panel.Alpha.Gui.csproj");
		Project(@"Alpha\Gui\Panels.cs", "[Panel(\"alpha\", \"Alpha\", Xaml = \"A.xaml\")] class A {}\n[Panel( \"alpha.more\" , \"More\")] class B {}\n// [Panel(\"x\"), not one\n");
		Project(@"Alpha\Gui\obj\Generated.cs", "[Panel(\"from-obj\", \"No\")] class G {}");
		Project(@"Beta\Commands\Alexander.Panel.Beta.csproj");
		Project(@"Tests\Whatever\Whatever.csproj");
		Project(@"Gamma\notes.txt", "no projects here");

		var found = PackageDiscovery.Find(panels);
		Check("packages are the folders with a Commands or Gui project", found.Select(layout => layout.Name).SequenceEqual(["Alpha", "Beta"]), string.Join(",", found.Select(layout => layout.Name)));

		var alpha = found[0];
		Check("a package's projects are found", alpha.CommandsProject!.EndsWith("Alexander.Panel.Alpha.csproj") && alpha.GuiProject!.EndsWith("Alexander.Panel.Alpha.Gui.csproj"));
		Check("panel ids come from the Gui sources, not obj", alpha.PanelIds.OrderBy(id => id).SequenceEqual(["alpha", "alpha.more"]), string.Join(",", alpha.PanelIds));
		Check("a package with only commands has no Gui part", found[1] is { GuiProject: null, GuiOutput: null, PanelIds.Count: 0 } && found[1].CommandsProject is not null);
		Check("the Gui output is where a desktop build puts it", alpha.GuiOutput == Path.Combine(panels, "Alpha", "Gui", "bin", "Debug", "net10.0-desktop", "Alexander.Panel.Alpha.Gui.dll"), alpha.GuiOutput);
		Check("the Commands output is where a build puts it", alpha.CommandsOutput == Path.Combine(panels, "Alpha", "Commands", "bin", "Debug", "net10.0", "Alexander.Panel.Alpha.dll"));
		Check("each part has its own id", alpha.IdOf(PackagePart.Gui) == "Alpha:gui" && alpha.IdOf(PackagePart.Commands) == "Alpha:commands");
		Check("a missing panels folder has no packages", PackageDiscovery.Find(Path.Combine(work, "nowhere")).Count == 0);

		Check("no stamp before a build", PackageStamp.Read(alpha, PackagePart.Gui) is null);
		PackageStamp.Write(alpha, PackagePart.Gui, "abc@1");
		Check("a stamp reads back", PackageStamp.Read(alpha, PackagePart.Gui) is { Fingerprint: "abc@1" });
		Check("the parts are stamped separately", PackageStamp.Read(alpha, PackagePart.Commands) is null);
		File.WriteAllText(PackageStamp.PathOf(alpha, PackagePart.Gui), "{ not json");
		Check("a broken stamp counts as none", PackageStamp.Read(alpha, PackagePart.Gui) is null);

		var guiFingerprint = PackageFingerprint.Of(alpha.GuiFolder!);
		Check("a stamp beside the output does not change the version", PackageFingerprint.Of(alpha.GuiFolder!) == guiFingerprint);
	}

	private static void LogTailing(string work) {
		var folder = Path.Combine(work, "tail-logs");
		Directory.CreateDirectory(folder);

		PanelActionRecord Record(string line, int process) {
			return new PanelActionRecord(DateTimeOffset.Now, "sample", "echo", line, CommandKind.Run, CommandOrigin.Exe, ActionOutcome.Ok, null, 1, "1.0", process);
		}

		var log = new FilePanelActionLog(folder);
		log.Write(Record("echo --text=before", 4242));

		var seen = new List<PanelActionRecord>();
		using var tail = new PanelLogTail(folder);
		tail.Appended += record => {
			lock (seen) {
				seen.Add(record);
			}
		};

		tail.Start();
		var file = FilePanelActionLog.PathFor(folder, "sample");
		tail.Poll(file);
		Check("what was logged before it started is not replayed", seen.Count == 0);

		log.Write(Record("echo --text=other", 4242));
		tail.Poll(file);
		Check("a record from another process is raised", seen.Count == 1 && seen[0].Line == "echo --text=other");

		log.Write(Record("echo --text=mine", Environment.ProcessId));
		tail.Poll(file);
		Check("this process's own records are skipped", seen.Count == 1);

		using (var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) {
			var half = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Record("echo --text=half", 7), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
			stream.Write(half, 0, half.Length);
		}

		tail.Poll(file);
		Check("a line still being written is waited for", seen.Count == 1);

		File.AppendAllText(file, "\n");
		tail.Poll(file);
		Check("it is raised once the line is complete", seen.Count == 2 && seen[1].Line == "echo --text=half");

		tail.Poll(file);
		Check("nothing is raised twice", seen.Count == 2);

		File.WriteAllText(file, "");
		log.Write(Record("echo --text=after-roll", 4242));
		tail.Poll(file);
		Check("a log that started over is read from its start", seen.Count == 3 && seen[2].Line == "echo --text=after-roll");

		File.AppendAllText(file, "not json at all\n");
		log.Write(Record("echo --text=after-junk", 4242));
		tail.Poll(file);
		Check("a line that is not a record is skipped", seen.Count == 4 && seen[3].Line == "echo --text=after-junk");

		log.Write(Record("echo --text=watched", 4242));
		var waited = Stopwatch.StartNew();

		while (waited.Elapsed < TimeSpan.FromSeconds(5)) {
			lock (seen) {
				if (seen.Count == 5) {
					break;
				}
			}

			Thread.Sleep(50);
		}

		Check("the folder watcher raises a new record by itself", seen.Count == 5 && seen[4].Line == "echo --text=watched", seen.Count.ToString());
	}

	private static async Task Building(string work) {
		var good = Path.Combine(work, "build-good");
		Directory.CreateDirectory(good);
		File.WriteAllText(Path.Combine(good, "Good.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Library</OutputType></PropertyGroup></Project>");
		File.WriteAllText(Path.Combine(good, "A.cs"), "public class A {}");

		var bad = Path.Combine(work, "build-bad");
		Directory.CreateDirectory(bad);
		File.WriteAllText(Path.Combine(bad, "Bad.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Library</OutputType></PropertyGroup></Project>");
		File.WriteAllText(Path.Combine(bad, "B.cs"), "public class B { int x = ; }");

		var builder = new DotnetBuilder();
		var built = await builder.BuildAsync(Path.Combine(good, "Good.csproj"), "net10.0");
		Check("a project that compiles builds", built.Succeeded && File.Exists(Path.Combine(good, "bin", "Debug", "net10.0", "Good.dll")), built.Errors);

		var broken = await builder.BuildAsync(Path.Combine(bad, "Bad.csproj"), "net10.0");
		Check("a project that doesn't compile fails", !broken.Succeeded);
		Check("the errors are the compiler's, with paths shortened to the project", broken.Errors.Contains("error CS") && broken.Errors.StartsWith("B.cs(") && !broken.Errors.Contains(bad), broken.Errors);
		Check("the .csproj tail is gone from an error", !broken.Errors.Contains("[") || !broken.Errors.Contains(".csproj"));
	}

	private static async Task LoadingCommandApps(string work, string? gitDll) {
		if (gitDll is null) {
			Console.WriteLine("(loader checks skipped: no path to Alexander.Panel.Git.dll given)");
			return;
		}

		var loaded = CommandAppLoader.Load(gitDll);
		Check("a command package loads into a context of its own", loaded.App.Name == "git" && loaded.App.GetType().Assembly != typeof(GitCommands).Assembly);
		Check("the framework is the host's, so the app is a PanelCommandApp here", loaded.App is PanelCommandApp && loaded.App.GetType().BaseType == typeof(PanelCommandApp));
		Check("its commands are all there", loaded.App.Commands.Select(command => command.Text).SequenceEqual(["repo", "show"]));

		var memory = new MemoryActionLog();
		loaded.App.Use(memory, null);
		var result = await loaded.App.RunAsync(["repo", $"--path={Path.Combine(work, "normal")}", "--json"], CommandOrigin.Gui);
		Check("a loaded app runs a command", result.Succeeded && JsonDocument.Parse(result.Text!).RootElement.GetProperty("name").GetString() == "Alexander", result.Text);
		Check("and logs it as a GUI action", memory.Records is [{ Origin: CommandOrigin.Gui, Command: "repo", Outcome: ActionOutcome.Ok }]);

		Check("generations load side by side", SideBySide(gitDll) == 3);
		Check("an unloaded generation is collected", Collected(await RunAndUnload(gitDll, Path.Combine(work, "normal"))));

		var broken = Path.Combine(work, "not-a-package");
		Directory.CreateDirectory(broken);
		File.Copy(Path.Combine(Path.GetDirectoryName(typeof(PanelCommandApp).Assembly.Location)!, "Alexander.Panels.Commands.dll"), Path.Combine(broken, "Alexander.Panels.Commands.dll"));
		var failure = Record.Catch(() => CommandAppLoader.Load(Path.Combine(broken, "Alexander.Panels.Commands.dll")));
		Check("an assembly with no command app is refused with a reason", failure is InvalidOperationException { Message: var message } && message.Contains("no command app"), failure?.Message);
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private static int SideBySide(string gitDll) {
		var generations = Enumerable.Range(0, 3).Select(_ => CommandAppLoader.Load(gitDll)).ToList();
		var count = generations.Select(each => each.App.GetType().Assembly).Distinct().Count();

		foreach (var generation in generations) {
			generation.Context.Unload();
		}

		return count;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private static async Task<WeakReference> RunAndUnload(string gitDll, string folder) {
		var loaded = CommandAppLoader.Load(gitDll);
		var answer = await loaded.App.RunAsync(["repo", $"--path={folder}", "--json"], CommandOrigin.Gui);
		var reference = new WeakReference(loaded.Context);

		if (!answer.Succeeded) {
			Console.WriteLine("(the command to unload after did not succeed: " + answer.Text + ")");
		}

		loaded.Context.Unload();
		return reference;
	}

	private static bool Collected(WeakReference reference) {		for (var attempt = 0; attempt < 20 && reference.IsAlive; attempt++) {
			GC.Collect();
			GC.WaitForPendingFinalizers();
			Thread.Sleep(20);
		}

		return !reference.IsAlive;
	}

	private static class Record {
		public static Exception? Catch(Action action) {
			try {
				action();
				return null;
			}
			catch (Exception exception) {
				return exception;
			}
		}
	}

	private static async Task ServiceLayerFace(string work) {
		var memory = new MemoryActionLog();
		var layer = (IServiceCommandLayer)new GitCommands().Use(memory, null);
		var result = await layer.ExecuteAsync(ParsedCommand.From($"repo --path \"{Path.Combine(work, "normal")}\""), CancellationToken.None);

		Check("the app is a service command layer", layer.Name == "git" && layer.Commands.Select(command => command.Text).SequenceEqual(["repo", "show"]));
		Check("the layer's answer is the command's text", result.Message is { } message && message.Contains("Repo: Alexander"));
		Check("a layer run is logged as a terminal action", memory.Records is [{ Origin: CommandOrigin.Terminal, Command: "repo" }]);
	}

	private static async Task ExeMode(string work, string gitDll) {
		var logs = Path.Combine(work, "exe-logs");
		var normal = Path.Combine(work, "normal");

		var help = await Run(gitDll, logs, "help");
		Check("exe help lists the commands and marks panel-only ones", help.Code == 0 && help.Out.Contains("repo") && help.Out.Contains("show") && help.Out.Contains("[panel only]"), help.Out);

		var flags = await Run(gitDll, logs, "help", "repo");
		Check("exe help <command> lists its flags", flags.Out.Contains("--path <value>") && flags.Out.Contains("--json"));

		var repo = await Run(gitDll, logs, "repo", "--path", normal);
		Check("exe runs a command and prints", repo.Code == 0 && repo.Out.Contains("Repo: Alexander"), repo.Out + repo.Err);

		var bad = await Run(gitDll, logs, "bogus");
		Check("exe exits 2 for a rejected command and says why on stderr", bad.Code == 2 && bad.Err.Contains("Unknown command"));

		var fail = await Run(gitDll, logs, "repo", "--path", Path.Combine(work, "nothing"));
		Check("exe exits 1 for a failed command", fail.Code == 1 && fail.Err.Contains("No .git folder"));

		var gui = await Run(gitDll, logs, "show", "--path", normal);
		Check("exe exits 3 for a panel-only command with no window", gui.Code == 3);

		var runs = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Run(gitDll, logs, "repo", "--path", normal)));
		Check("twelve exes at once all succeed", runs.All(run => run.Code == 0));

		var records = FilePanelActionLog.Read(logs, "git", 1000);
		Check("every exe run is in the panel's log: 4 first + 12 parallel (help is not an action)", records.Count == 16, records.Count.ToString());
		Check("they are recorded as coming from the exe, from several processes", records.All(record => record.Origin == CommandOrigin.Exe) && records.Select(record => record.ProcessId).Distinct().Count() >= 12);
		Check("the log tells rejected, failed and not delivered apart", records.Any(record => record.Outcome == ActionOutcome.Rejected) && records.Any(record => record.Outcome == ActionOutcome.Failed) && records.Any(record => record.Outcome == ActionOutcome.NotDelivered));
	}

	private static async Task<(int Code, string Out, string Err)> Run(string dll, string logs, params string[] arguments) {
		var start = new ProcessStartInfo("dotnet") {
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false
		};

		start.ArgumentList.Add(dll);

		foreach (var argument in arguments) {
			start.ArgumentList.Add(argument);
		}

		start.Environment[FilePanelActionLog.LogFolderVariable] = logs;
		using var process = Process.Start(start)!;
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync();
		return (process.ExitCode, await output, await error);
	}
}
