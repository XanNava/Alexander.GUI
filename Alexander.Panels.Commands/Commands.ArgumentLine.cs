using System.Text;
using System.Text.RegularExpressions;

using Alexander.Services.Contracts;

namespace Alexander.Panels.Commands;

/// <include file="Docs/Commands.xml" path="docs/member[@name='ArgumentLine']/*" />
public static partial class ArgumentLine {
	public const string Hidden = "(hidden)";
	public const int MaxLoggedValue = 200;

	[GeneratedRegex("""(?<flag>--[\w-]*?(?:api-key|password|passphrase|token|secret))(?![\w-])(?<sep>=|\s+)(?!--)(?<value>"(?:\\"|[^"])*"|'(?:\\'|[^'])*'|"[^"]*$|'[^']*$|[^\s"']+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex SecretValue();

	[GeneratedRegex("""^--[\w-]*?(?:api-key|password|passphrase|token|secret)$""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex SecretName();

	public static ParsedCommand Parse(IReadOnlyList<string> tokens) {
		var words = new List<string>();
		var flags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var bareFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var index = 0;

		while (index < tokens.Count && !tokens[index].StartsWith("--", StringComparison.Ordinal)) {
			words.Add(tokens[index++]);
		}

		while (index < tokens.Count) {
			var token = tokens[index++];

			if (!token.StartsWith("--", StringComparison.Ordinal)) {
				throw new CommandValidationException("Unexpected command argument. Quote values containing spaces.");
			}

			var equalsIndex = token.IndexOf('=');
			string name;
			string value;

			if (equalsIndex >= 0) {
				name = token[..equalsIndex];
				value = token[(equalsIndex + 1)..];
			} else {
				name = token;

				if (index >= tokens.Count || tokens[index].StartsWith("--", StringComparison.Ordinal)) {
					value = "true";
					bareFlags.Add(name);
				} else {
					value = tokens[index++];
				}
			}

			if (name.Length <= 2 || !flags.TryAdd(name, value)) {
				throw new CommandValidationException("Invalid or duplicate command flag.");
			}
		}

		return new ParsedCommand(string.Join(' ', words), flags, bareFlags);
	}

	public static string Describe(ParsedCommand command) {
		var builder = new StringBuilder(command.Text);

		foreach (var (name, value) in command.Flags) {
			builder.Append(' ').Append(name);

			if (command.BareFlags.Contains(name)) {
				continue;
			}

			builder.Append('=').Append(Quote(SecretName().IsMatch(name) ? Hidden : Clip(value)));
		}

		return builder.ToString();
	}

	public static string Redact(string line) {
		return string.IsNullOrEmpty(line)
			? line
			: SecretValue().Replace(line, match => match.Groups["value"].Value == Hidden ? match.Value : $"{match.Groups["flag"].Value}={Hidden}");
	}

	public static string Join(IReadOnlyList<string> tokens) {
		return Redact(string.Join(' ', tokens.Select(token => Quote(Clip(token)))));
	}

	public static string Clip(string text) {
		var single = text.Replace("\r", "").Replace("\n", "\\n");
		return single.Length > MaxLoggedValue ? $"{single[..MaxLoggedValue]}...(+{single.Length - MaxLoggedValue} more)" : single;
	}

	private static string Quote(string value) {
		return value.Length == 0 || value.Any(character => char.IsWhiteSpace(character) || character is '"' or '\'')
			? "\"" + value.Replace("\"", "\\\"") + "\""
			: value;
	}
}
