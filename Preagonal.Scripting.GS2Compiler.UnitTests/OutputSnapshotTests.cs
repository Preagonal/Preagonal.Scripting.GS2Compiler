using System.Security.Cryptography;

namespace Preagonal.Scripting.GS2Compiler.UnitTests;

/// <summary>
/// Detects unintended output changes. The snapshot records what this compiler emitted, not what the official compiler emits.
/// Run the tests with UPDATE_OUTPUT_SNAPSHOT=1 to record an intended change, then review the difference in output.tsv.
/// </summary>
public class OutputSnapshotTests : TestBase
{
	private static readonly string                          SnapshotDirectory = Path.Combine(FindRepoRoot(), "tests", "snapshots");
	private static readonly string                          SnapshotPath      = Path.Combine(SnapshotDirectory, "output.tsv");
	private static readonly bool                            Update            = Environment.GetEnvironmentVariable("UPDATE_OUTPUT_SNAPSHOT") == "1";
	private static readonly Lazy<Dictionary<string, Input>> Inputs            = new(() => ReadInputs().ToDictionary(input => input.Key, StringComparer.Ordinal));

	private static readonly Lazy<Dictionary<string, string>> Snapshot =
		new(() => File.ReadAllLines(SnapshotPath).Select(line => line.Split('\t', 2)).ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal));

	public static IEnumerable<object[]> InputKeys() => Inputs.Value.Keys.Select(key => new object[] { key });

	[Theory]
	[MemberData(nameof(InputKeys))]
	public void Given_recorded_input_When_compiling_Then_output_is_unchanged(string key)
	{
		if (Update) return;
		Assert.True(Snapshot.Value.TryGetValue(key, out var expected), $"'{key}' has no recorded output.");
		Assert.Equal(expected, Describe(Inputs.Value[key]));
	}

	[Fact]
	public void Given_recorded_outputs_When_listing_inputs_Then_every_output_has_an_input()
	{
		if (Update) File.WriteAllText(SnapshotPath, string.Concat(Inputs.Value.Values.OrderBy(input => input.Key, StringComparer.Ordinal).Select(input => $"{input.Key}\t{Describe(input)}\n")));
		Assert.Empty(Snapshot.Value.Keys.Except(Inputs.Value.Keys));
	}

	private static IEnumerable<Input> ReadInputs()
	{
		var tests = Path.Combine(FindRepoRoot(), "tests");
		foreach (var path in Directory.EnumerateFiles(tests, "*.gs2", SearchOption.AllDirectories))
		{
			var code = File.ReadAllText(path);
			var name = Path.GetRelativePath(tests, path).Replace('\\', '/');
			foreach (var grammar in Enum.GetValues<ScriptGrammar>()) yield return new($"{grammar} {name}", code, grammar);
		}

		foreach (var grammar in Enum.GetValues<ScriptGrammar>())
		foreach (var (index, code) in File.ReadAllLines(Path.Combine(SnapshotDirectory, $"{grammar.ToString().ToLowerInvariant()}-snippets.txt")).Index())
			yield return new($"{grammar} snippet {index + 1:D3}", code, grammar);
	}

	private static string Describe(Input input)
	{
		try
		{
			var result = Interface.CompileCode(input.Code, grammar: input.Grammar);
			if (!result.Success) return "error " + result.ErrMsg!.ReplaceLineEndings("\\n").Replace("\t", "\\t");
			return $"{result.ByteCode.Length} {Convert.ToHexStringLower(SHA256.HashData(result.ByteCode))} [{string.Join(',', result.JoinedClasses)}]";
		}
		catch (Exception exception)
		{
			return "throws " + exception.GetType().Name;
		}
	}

	private sealed record Input(string Key, string Code, ScriptGrammar Grammar);
}