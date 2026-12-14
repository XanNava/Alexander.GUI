using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Alexander.Gui.Panels.Workers;

public sealed partial class WorkerRunner
{
	// Names to .wrk paths in this folder: by file name or by the name inside,
	// either way ignoring case; * (or "all") is every other one, by name.
	private (List<string> Found, List<string> Missing) Resolve(string names, string? self) {
		return ResolveIn(folder, names, self);
	}

	// The same for any folder (worker versions follow the workers a Worker step runs).
	public static (List<string> Found, List<string> Missing) ResolveIn(string folder, string names, string? self) {
		var all = Directory.Exists(folder)
			? Directory.EnumerateFiles(folder, "*" + WorkerFile.Extension).Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase).ToList()
			: [];

		var trimmed = names.Trim();

		if (trimmed is "*" || trimmed.Equals("all", StringComparison.OrdinalIgnoreCase)) {
			// Sub-workers (split off a TODO item) run on their own, not with *.
			return (all.Where(path => !string.Equals(path, self, StringComparison.OrdinalIgnoreCase) && ParentOf(path) is null).ToList(), []);
		}

		var found = new List<string>();
		var missing = new List<string>();

		foreach (var name in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
			var bare = name.EndsWith(WorkerFile.Extension, StringComparison.OrdinalIgnoreCase) ? name[..^WorkerFile.Extension.Length] : name;
			var match = all.FirstOrDefault(path => string.Equals(Path.GetFileNameWithoutExtension(path), bare, StringComparison.OrdinalIgnoreCase))
				?? all.FirstOrDefault(path => string.Equals(NameInside(path), bare, StringComparison.OrdinalIgnoreCase));

			if (match is null) {
				missing.Add(name);
			} else {
				found.Add(match);
			}
		}

		return (found, missing);
	}

	private static string? ParentOf(string path) {
		try {
			return WorkerFile.Load(path).Parent;
		}
		catch {
			return null;
		}
	}

	private static string? NameInside(string path) {
		try {
			return WorkerFile.Load(path).Name;
		}
		catch {
			return null;
		}
	}

	// The step as a conversation, like a chat: the first turn is the
	// instruction (what you typed, the run's variables, what it asked
	// before with your answers, how to ask for more); then its answers and
	// your replies, in order; last, your new reply. A reply to an attempt
	// that got no answer (refused, say) says so, since that attempt isn't
	// in the conversation. Roles: "user" and "assistant".
	// filesApart: attached files aren't written into the text (they go
	// along as files - the Claude app's window).
	internal List<(string Role, string Text)> ComposeTurns(string instruction, WorkerCommand command, bool filesApart = false) {
		// {url} in the instruction is the variable's value, as in terminal commands.
		var first = new StringBuilder(WorkerVariables.Substitute(instruction.Trim(), Variables));

		if (Variables.Count > 0) {
			first.Append("\n\nVariables set for this run (use them; don't ask for them):");

			foreach (var (name, value) in Variables) {
				first.Append($"\n- {name} = {value}");
			}
		}

		first.Append(GoalText(command));
		first.Append(SplitBackground(command));
		first.Append(ParentBackground(command));

		if (!filesApart) {
			first.Append(AttachedText(command.Attachments, "Files attached to this step"));
		}

		first.Append(FolderContext(instruction, command));

		if (command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {
			first.Append("\n\nYou asked earlier, and the user answered:");

			foreach (var question in answered) {
				first.Append($"\nQ: {question.Text}\n{question.AnswerLine()}");
			}
		}

		first.Append(QuestionStepsText(command));
		first.Append(TodoContext(command));
		first.Append(EndingInstructions);

		var turns = new List<(string Role, string Text)> { ("user", first.ToString()) };

		foreach (var entry in (command.Thread ?? []).TakeLast(MaxThreadSent)) {
			var text = entry.Text.Trim();
			text = text.Length <= MaxThreadEntry ? text : text[..MaxThreadEntry] + " …";
			turns.Add((entry.Role == ThreadEntry.You ? "user" : "assistant", text));
		}

		if (!string.IsNullOrWhiteSpace(command.PendingReply)) {
			var reply = command.PendingReply.Trim() + (filesApart ? "" : AttachedText(command.PendingAttachments, "Files attached to this message"));

			// The last attempt failed: the reply's about that, so say what happened.
			if (command.LastExitCode is 1 && !command.OutputCleared && command.LastOutput?.Trim() is { Length: > 0 } failed) {
				failed = failed.Length <= 1000 ? failed : failed[..1000] + " …";
				reply = $"(My last message got no answer from you - Alexander reported: {failed.ReplaceLineEndings(" ")})\n\n{reply}";
			}

			turns.Add(("user", reply));
		} else if (turns[^1].Role == "assistant") {
			// Asked something, and got answers (in the first turn): carry on.
			turns.Add(("user", "I've answered your questions (see above). Please carry on."));
		}

		return turns;
	}

	// One AI step's request: the conversation as turns ("ai.step"), or -
	// on a Core from before that call - as one prompt.
	private async Task<AiAnswer> AskStepAsync(string instruction, WorkerCommand command, string? input, CancellationToken token) {
		// The Claude app's window is open (and the terminal's gear lets it be
		// used): the step goes in there, like typing it, not to the API.
		if (AllowClaudeApp && ClaudeApp.Ready) {
			if (stepProject is not null) {
				Emit("    note: that window has its own file access - the rules for the project are only asked for in the prompt there, not held", false);
			}

			return await AskClaudeAppAsync(instruction, command, input, token);
		}

		if (Call is not null && !stepCallMissing) {
			var payload = System.Text.Json.Nodes.JsonNode.Parse("{}")!.AsObject();
			var messages = new System.Text.Json.Nodes.JsonArray();

			foreach (var (role, text) in ComposeTurns(instruction, command)) {
				messages.Add(new System.Text.Json.Nodes.JsonObject { ["role"] = role, ["text"] = text });
			}

			payload["messages"] = messages;

			if (input is not null) {
				payload["input"] = input;
			}

			payload["folder"] = folder;

			// The folders its file tools may read (a Claude client reads files
			// itself; others just get the listings in the first turn).
			var roots = new System.Text.Json.Nodes.JsonArray();

			foreach (var root in StepFolders(instruction, command)) {
				roots.Add(root);
			}

			payload["roots"] = roots;

			// The step's own permissions (its card's menu), else the worker's
			// (header menu / Permissions panel), read fresh for each step.
			// "unsafe" too when all are on.
			if (command.Permissions is not null || workerPath is not null) {
				var permissions = command.Permissions?.Copy() ?? WorkerFile.ReadPermissions(workerPath!);

				// A project's files stay as they are: nothing outside AI folders may be changed,
				// whatever the permissions say.
				if (stepProject is not null) {
					permissions = AiProject.Clamp(permissions);
				}

				payload["permissions"] = permissions.ToJson();

				if (permissions.IsAll) {
					payload["unsafe"] = true;
				}
			}

			// The step's autocompact setting (its gear line): the older parts of the conversation are
			// shortened once it's this big. None = the model's whole window.
			if (command.Settings?.CompactJson() is { } compact) {
				payload["compact"] = compact;
			}

			try {
				var result = await Call("ai.step", payload.ToJsonString(), token);

				// The Claude app's usage (if it's open), for the usage window - not by a run that keeps off the window.
				if (AllowClaudeApp) {
					ClaudeApp.NoteUsage();
				}

				// What it looked at, before the answer: "read Assets\X.cs" ...
				if (System.Text.Json.Nodes.JsonNode.Parse(result ?? "{}") is System.Text.Json.Nodes.JsonObject parsed
					&& parsed["reads"] is System.Text.Json.Nodes.JsonArray reads && reads.Count > 0) {
					// Changes and commands run counted apart from what it looked at.
					var changes = reads.Count(read => ((string?)read ?? "").Split(' ')[0] is "created" or "wrote" or "copied" or "edited" or "replaced" or "moved" or "deleted");
					var ran = reads.Count(read => ((string?)read ?? "").StartsWith("ran ", StringComparison.Ordinal));
					// Autocompact's notes ("autocompact: shortened ...") aren't things it looked at.
					var compacted = reads.Count(read => ((string?)read ?? "").StartsWith("autocompact:", StringComparison.Ordinal));
					var looked = reads.Count - changes - ran - compacted;
					var parts = new List<string> { $"looked at {looked} thing{(looked == 1 ? "" : "s")}" };

					if (compacted > 0) {
						parts.Add("shortened the conversation");
					}

					if (changes > 0) {
						parts.Add($"made {changes} change{(changes == 1 ? "" : "s")}");
					}

					if (ran > 0) {
						parts.Add($"ran {ran} command{(ran == 1 ? "" : "s")}");
					}

					Emit($"    {string.Join(", ", parts)}{(changes > 0 ? " (/undo in the command window takes the changes back)" : "")}:", false);

					foreach (var read in reads) {
						Emit($"      {read}", false);
					}
				}

				// The files it made or changed go on the step's file log.
				if (System.Text.Json.Nodes.JsonNode.Parse(result ?? "{}") is System.Text.Json.Nodes.JsonObject withFiles
					&& withFiles["files"] is System.Text.Json.Nodes.JsonArray files && files.Count > 0) {
					command.Files ??= [];
					var now = DateTimeOffset.Now;

					foreach (var file in files.OfType<System.Text.Json.Nodes.JsonObject>()) {
						if ((string?)file["path"] is { Length: > 0 } filePath) {
							command.Files.Add(new FileLogEntry { Path = filePath, Action = (string?)file["action"] ?? "", At = now });
						}
					}

					if (command.Files.Count > WorkerCommand.MaxFileLog) {
						command.Files.RemoveRange(0, command.Files.Count - WorkerCommand.MaxFileLog);
					}
				}

				return JsonSerializer.Deserialize<AiAnswer>(result ?? "", StepJson)
					?? throw new InvalidOperationException("The AI step's answer was empty.");
			}
			catch (InvalidOperationException exception) when (exception.Message.Contains("no call named", StringComparison.OrdinalIgnoreCase)
				|| exception.Message.Contains("can't take named calls", StringComparison.OrdinalIgnoreCase)) {
				stepCallMissing = true;
			}
			catch (JsonException exception) {
				throw new InvalidOperationException($"The AI step's answer couldn't be read: {exception.Message}");
			}
		}

		return await ask!(ComposePrompt(instruction, command), input, token);
	}

	// One AI step through the Claude app's window (ClaudeApp): what's new is
	// pasted into the chat showing there - the whole first message on a
	// fresh run, after that only your reply or your answers, since that chat
	// has the rest - with the attached files as files. Claude's reply is read
	// back from the chat. No file tools of Alexander's, no API request.
	private async Task<AiAnswer> AskClaudeAppAsync(string instruction, WorkerCommand command, string? input, CancellationToken token) {
		var turns = ComposeTurns(instruction, command, filesApart: true);
		var fresh = turns.Count == 1;
		var text = new StringBuilder(turns[^1].Text);

		// Answers to its questions sit in the first message, which isn't sent again.
		if (!fresh && string.IsNullOrWhiteSpace(command.PendingReply)
			&& command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {

			text.Clear().Append("My answers to your questions:");

			foreach (var question in answered) {
				text.Append($"\nQ: {question.Text}\n{question.AnswerLine()}");
			}

			text.Append("\n\nPlease carry on.");
		}

		if (fresh && !string.IsNullOrEmpty(input)) {
			text.Append("\n\nInput (the output of the command before this step):\n").Append(input);
		}

		var files = ((fresh ? command.Attachments : command.PendingAttachments) ?? [])
			.Where(File.Exists)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();

		if (files.Count > 0) {
			text.Append($"\n\nAttached: {string.Join(", ", files.Select(Path.GetFileName))}");
		}

		text.Append(ClaudeApp.BlockNote);

		Emit($"    sent to the Claude app's window ({(fresh ? "the whole step" : "your reply")}" +
			$"{(files.Count > 0 ? $", {files.Count} file{(files.Count == 1 ? "" : "s")}" : "")}) - waiting for Claude to finish there…", false);

		var sent = text.ToString();
		var earlier = ClaudeApp.LastReply;
		var reply = await ClaudeApp.SendAsync(sent, files, token);

		// An empty reply, our own message read back or the last reply again is not an answer: the step
		// did nothing, so it doesn't finish (a plan then repairs it after the others).
		if (ClaudeApp.WhyNotAnAnswer(sent, reply.Reply, earlier) is { } why) {
			throw new InvalidOperationException($"{why} The step did nothing, so it doesn't count as finished.");
		}

		if (reply.TimedOut) {
			Emit("    Claude was still going when the wait ran out: this is what its window showed by then.", true);
		}

		var answer = ClaudeApp.WithFences(reply.Reply);
		return new AiAnswer(answer, ClaudeApp.ProfileId, ClaudeApp.Model, sent.Length / 4, answer.Length / 4, true, 0m);
	}

	// This Core has no "ai.step" (built before it): one prompt instead, for
	// the rest of this run (a reloaded Core may have it by the next).
	private bool stepCallMissing;

	// One AI step: exit code 0 with the answer, or 1 with why it stopped.
	// capture: keep the answer for the next command instead of showing it.
	// The instruction as sent: what you typed, then the run's variables,
	// then what it asked you before and your answers, then how to ask for
	// more (a ```questions block, which RunAiAsync takes out of the answer).
	internal string ComposePrompt(string instruction, WorkerCommand command) {
		var prompt = new StringBuilder(WorkerVariables.Substitute(instruction.Trim(), Variables));

		if (Variables.Count > 0) {
			prompt.Append("\n\nVariables set for this run (use them; don't ask for them):");

			foreach (var (name, value) in Variables) {
				prompt.Append($"\n- {name} = {value}");
			}
		}

		prompt.Append(GoalText(command));
		prompt.Append(SplitBackground(command));
		prompt.Append(ParentBackground(command));
		prompt.Append(AttachedText(command.Attachments, "Files attached to this step"));
		prompt.Append(FolderContext(instruction, command));

		if (command.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {
			prompt.Append("\n\nYou asked earlier, and the user answered:");

			foreach (var question in answered) {
				prompt.Append($"\nQ: {question.Text}\n{question.AnswerLine()}");
			}
		}

		// The step's whole conversation so far, oldest first.
		if (command.Thread is { Count: > 0 } thread) {
			prompt.Append("\n\nThis step's conversation so far:");

			foreach (var entry in thread.TakeLast(MaxThreadSent)) {
				var text = entry.Text.Trim();
				text = text.Length <= MaxThreadEntry ? text : text[..MaxThreadEntry] + " …";
				prompt.Append($"\n\n{(entry.Role == ThreadEntry.You ? "User" : "You (the AI)")}: {text}");
			}
		}

		prompt.Append(QuestionStepsText(command));
		prompt.Append(TodoContext(command));
		prompt.Append(EndingInstructions);

		// What the user just typed under the output goes last. With no
		// conversation to reply into (a step that finished, or stopped -
		// say, refused), what it gave last time comes first, so a question
		// about it ("why did it stop?") makes sense.
		if (!string.IsNullOrWhiteSpace(command.PendingReply)) {
			if (command.Thread is not { Count: > 0 } && !command.OutputCleared && command.LastOutput?.Trim() is { Length: > 0 } last) {
				last = last.Length <= MaxThreadEntry ? last : last[..MaxThreadEntry] + " …";
				prompt.Append($"\n\nWhat this step gave last time{(command.LastExitCode is { } code and not 0 ? $" (it didn't complete, exit code {code})" : "")}:\n{last}");
			}

			prompt.Append($"\n\nThe user replies: {command.PendingReply.Trim()}");
		}

		return prompt.ToString();
	}

	// Attached files (📎) in a message: a text file's contents (up to
	// MaxAttachedFile each, MaxAttachedTotal in all); anything else - big,
	// or not text - by its path, for the AI's file tools (its folder is open
	// to the step: StepFolders).
	private const int MaxAttachedFile = 200_000;
	private const int MaxAttachedTotal = 400_000;

	public static string AttachedText(IEnumerable<string>? paths, string heading) {
		var list = paths?.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

		if (list is not { Count: > 0 }) {
			return "";
		}

		var text = new StringBuilder($"\n\n{heading}:");
		var total = 0L;

		foreach (var path in list) {
			try {
				var info = new FileInfo(path);

				if (!info.Exists) {
					text.Append($"\n\n--- {path} (not found) ---");
					continue;
				}

				var isText = LooksLikeText(path);

				if (isText && info.Length <= MaxAttachedFile && total + info.Length <= MaxAttachedTotal) {
					var content = File.ReadAllText(path);
					total += content.Length;
					text.Append($"\n\n--- {path} ---\n{content.TrimEnd()}\n--- end of {Path.GetFileName(path)} ---");
				} else {
					text.Append($"\n\n--- {path} ({info.Length:N0} bytes{(isText ? "" : ", not text")}) - not included here: read it with your file tools if you need it ---");
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				text.Append($"\n\n--- {path} (couldn't be read: {exception.Message}) ---");
			}
		}

		return text.ToString();
	}

	// No NUL bytes in its first 8 KB: text.
	private static bool LooksLikeText(string path) {
		try {
			using var stream = File.OpenRead(path);
			var buffer = new byte[8192];
			var read = stream.Read(buffer, 0, buffer.Length);
			return Array.IndexOf(buffer, (byte)0, 0, read) < 0;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return false;
		}
	}

	// The step's end goal (the second box on its card), as the AI is told it: what success looks like.
	private static string GoalText(WorkerCommand command) {
		return string.IsNullOrWhiteSpace(command.Goal)
			? ""
			: $"\n\nThe goal for this task - what success looks like (work towards it, and say plainly what is still missing):\n{command.Goal.Trim()}";
	}

	// A step split off another worker: what that one knew, as background.
	private static string SplitBackground(WorkerCommand command) {
		return string.IsNullOrWhiteSpace(command.Context) ? "" : $"\n\nBackground:\n{command.Context.Trim()}";
	}

	// A sub-worker's AI step: the conversations of the workers above it - its
	// parent's AI steps, then the parent's parent's... - as background, in the
	// first message of every ask (the conversation is sent whole each time).
	// A step split off a TODO item already has that step's (Context): then
	// from the grandparent up. Capped, so a long history costs at most so much.
	private const int MaxParentLevels = 4;
	private const int MaxParentBackground = 40_000;
	private const int MaxParentEntries = 12;
	private const int MaxParentEntry = 4000;

	private string ParentBackground(WorkerCommand command) {
		if (workerPath is null) {
			return "";
		}

		static string Clip(string text, int most) => text.Length <= most ? text : text[..most] + " …";

		var text = new StringBuilder();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(workerPath) };
		var at = workerPath;
		var skip = !string.IsNullOrWhiteSpace(command.Context) ? 1 : 0;

		for (var level = 0; level < MaxParentLevels + skip; level++) {
			WorkerFile current;

			try {
				current = WorkerFile.Load(at);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				break;
			}

			if (current.Parent is not { } parentName || Path.GetDirectoryName(Path.GetFullPath(at)) is not { } here) {
				break;
			}

			var parentPath = Path.Combine(here, parentName);

			if (!File.Exists(parentPath) || !seen.Add(Path.GetFullPath(parentPath))) {
				break;
			}

			at = parentPath;

			if (level < skip) {
				continue;
			}

			WorkerFile parent;

			try {
				parent = WorkerFile.Load(parentPath);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
				break;
			}

			var name = Path.GetFileNameWithoutExtension(parentPath);
			var steps = parent.Commands.Where(step => step.IsAi && (step.Thread is { Count: > 0 } || !step.OutputCleared && !string.IsNullOrWhiteSpace(step.LastOutput))).ToList();

			if (steps.Count == 0) {
				continue;
			}

			text.AppendLine().AppendLine($"{(level - skip == 0 ? "The worker this one is part of" : "Above that, the worker")} \"{name}\":");

			foreach (var step in steps) {
				text.AppendLine().AppendLine($"Its step {parent.Commands.IndexOf(step) + 1}: {Clip(step.Render().Trim(), MaxParentEntry)}");

				if (step.Questions?.Where(question => question.IsAnswered).ToList() is { Count: > 0 } answered) {
					text.AppendLine("It asked, and the user answered:");

					foreach (var question in answered) {
						text.AppendLine($"Q: {question.Text}").AppendLine(question.AnswerLine());
					}
				}

				if (step.Thread is { Count: > 0 } thread) {
					text.AppendLine($"Its conversation{(thread.Count > MaxParentEntries ? " (the latest turns)" : "")}:");

					foreach (var entry in thread.TakeLast(MaxParentEntries)) {
						text.AppendLine($"{(entry.Role == ThreadEntry.You ? "User" : "AI")}: {Clip(entry.Text.Trim(), MaxParentEntry)}");
					}
				} else if (step.LastOutput?.Trim() is { Length: > 0 } output) {
					text.AppendLine("Its last answer:").AppendLine(Clip(output, MaxParentEntry));
				}

				if (step.Todos is { Count: > 0 } todos) {
					text.AppendLine("Its TODO list:");

					foreach (var item in todos) {
						text.AppendLine($"{(item.Done ? "[x]" : "[ ]")} {item.Text}");
					}
				}
			}
		}

		if (text.Length == 0) {
			return "";
		}

		var background = text.ToString().Trim();

		// The newest part matters most: a long history keeps its end.
		if (background.Length > MaxParentBackground) {
			background = "(earlier part left out) …\n" + background[^MaxParentBackground..];
		}

		return $"\n\nBackground - the workers this step's worker belongs to (what they were asked and said; use it as context, the task is the instruction above):\n{background}";
	}

	// What's in the folders the step is about - the worker's folder, and any
	// variable that names a folder (url=C:\Projects\Game) - as names and
	// sizes, since the AI can't open files. Breadth-first, a few levels,
	// skipping build output and caches (bin, obj, .git, Unity's Library...),
	// up to MaxListed entries a folder: enough to see how a project is laid
	// out without sending a whole drive (each entry costs a few tokens).
	internal string FolderContext(string instruction, WorkerCommand command) {
		var text = new StringBuilder();
		var folders = StepFolders(instruction, command);

		foreach (var root in folders) {
			// The project: what the step is about, and the rules for it (AiProject).
			if (stepProject is not null && SameFolder(root, stepProject)) {
				text.Append(AiProject.Guidance(stepProject));
				text.Append($"What's in {root} - names and sizes; use your file tools to look inside:");
				text.Append(ListFolder(root, MaxDepth));
				continue;
			}

			// The worker's own folder is where it lives, not what it's about: one level.
			var own = SameFolder(root, folder);
			text.Append($"\n\nWhat's in {root}{(own ? " (the worker's own folder)" : "")} - names and sizes; " +
				"use your file tools to look inside, if you have them, or ask the user for what you need:");
			text.Append(ListFolder(root, own ? 1 : MaxDepth));
		}

		return text.ToString();
	}

	// The folders an AI step is about - and the only ones its file tools may
	// read: the worker's own folder; any variable that's a folder
	// (url=C:\Projects\Game); and any folder path written in the instruction,
	// your answers to its questions or your replies.
	internal List<string> StepFolders(string instruction, WorkerCommand command) {
		var folders = new List<string> { folder };

		void Add(string candidate) {
			if (folders.Count < MaxFoldersListed && !folders.Any(known => SameFolder(known, candidate))) {
				folders.Add(candidate);
			}
		}

		// The project (a Folder part): next after the worker's own folder.
		if (stepProject is not null) {
			Add(stepProject);
		}

		foreach (var value in Variables.Values) {
			var candidate = value.Trim().Trim('"');

			if (candidate.Length > 2 && Path.IsPathRooted(candidate) && Directory.Exists(candidate)) {
				Add(candidate);
			}
		}

		// Attached files that aren't in the message (big, or not text): their
		// folders, so the step's file tools can read them.
		foreach (var attached in (command.Attachments ?? []).Concat(command.PendingAttachments ?? [])) {
			try {
				var info = new FileInfo(attached);

				if (info.Exists && (info.Length > MaxAttachedFile || !LooksLikeText(attached)) && info.DirectoryName is { } where) {
					Add(where);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) {
				// Not readable: left out.
			}
		}

		var written = new List<string> { WorkerVariables.Substitute(instruction, Variables) };
		written.AddRange(command.Questions?.Select(question => question.Answer ?? "") ?? []);
		written.AddRange(command.Thread?.Where(entry => entry.Role == ThreadEntry.You).Select(entry => entry.Text) ?? []);
		written.Add(command.PendingReply ?? "");
		written.Add(command.Context ?? "");

		foreach (var path in written.SelectMany(MentionedFolders)) {
			Add(path);
		}

		return folders;
	}

	private static bool SameFolder(string one, string other) {
		return string.Equals(Path.GetFullPath(one).TrimEnd('\\', '/'), Path.GetFullPath(other).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
	}

	// "C:\Projects\Game\Assets  The tool is in there" -> C:\Projects\Game\Assets:
	// from a drive letter, the longest stretch that's a real folder (or a
	// file's folder) - paths can hold spaces, and words can follow them.
	private static IEnumerable<string> MentionedFolders(string text) {
		foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text ?? "", @"[A-Za-z]:[\\/][^\r\n""<>|*?]*")) {
			var candidate = match.Value;

			while (candidate.Length > 3) {
				var trimmed = candidate.TrimEnd(' ', '.', ',', ';', ':', ')', '\'', '!', '?');

				// Directory/File.Exists don't throw: a bad path is just "no".
				if (Directory.Exists(trimmed)) {
					yield return trimmed;
					break;
				}

				if (File.Exists(trimmed) && Path.GetDirectoryName(trimmed) is { } parent) {
					yield return parent;
					break;
				}

				// One word shorter.
				var cut = trimmed.LastIndexOfAny([' ', '\t', ',', ';']);

				if (cut <= 3) {
					break;
				}

				candidate = trimmed[..cut];
			}
		}
	}

	private const int MaxListed = 200;
	private const int MaxFilesPerFolder = 20;
	private const int MaxDepth = 4;
	private const int MaxFoldersListed = 5;

	private static string ListFolder(string root, int maxDepth) {
		var lines = new StringBuilder();
		var queue = new Queue<(string Path, int Depth)>([(root, 0)]);
		var listed = 0;
		var more = 0;

		while (queue.Count > 0) {
			var (current, depth) = queue.Dequeue();
			IEnumerable<FileSystemInfo> entries;

			try {
				entries = new DirectoryInfo(current).EnumerateFileSystemInfos()
					.Where(entry => !entry.Attributes.HasFlag(System.IO.FileAttributes.Hidden) && !entry.Attributes.HasFlag(System.IO.FileAttributes.System))
					.Where(entry => !entry.Name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))   // Unity's sidecar files
					.OrderBy(entry => entry is FileInfo)
					.ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
					.ToList();
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) {
				lines.Append($"\n  {Path.GetRelativePath(root, current)}\\ (can't be listed: {exception.Message})");
				continue;
			}

			// Every folder (the layout), but only the first few files of each:
			// a folder of 200 dialog lines mustn't crowd out the rest.
			var files = entries.OfType<FileInfo>().ToList();
			var shownFiles = files.Take(MaxFilesPerFolder).ToList();

			foreach (var entry in entries.Where(entry => entry is DirectoryInfo).Concat(shownFiles)) {
				if (listed >= MaxListed) {
					more++;
					continue;
				}

				var relative = Path.GetRelativePath(root, entry.FullName);

				if (entry is DirectoryInfo directory) {
					var skipped = SkippedFolders.Contains(directory.Name);
					lines.Append($"\n  {relative}\\{(skipped ? "  (not listed: build output or cache)" : "")}");

					if (!skipped && depth + 1 < maxDepth) {
						queue.Enqueue((directory.FullName, depth + 1));
					}
				} else if (entry is FileInfo file) {
					lines.Append($"\n  {relative}  ({file.Length:N0} bytes)");
				}

				listed++;
			}

			if (files.Count > shownFiles.Count && listed < MaxListed) {
				var kinds = files.Skip(shownFiles.Count)
					.GroupBy(file => file.Extension.Length > 0 ? file.Extension.ToLowerInvariant() : "(no extension)")
					.OrderByDescending(group => group.Count())
					.Select(group => $"{group.Count()} {group.Key}");

				lines.Append($"\n  {Path.GetRelativePath(root, current)}\\… {files.Count - shownFiles.Count} more files ({string.Join(", ", kinds)})");
			}
		}

		if (listed == 0) {
			lines.Append("\n  (empty)");
		}

		if (more > 0) {
			lines.Append($"\n  … and {more} more entries not listed");
		}

		return lines.ToString();
	}
}
