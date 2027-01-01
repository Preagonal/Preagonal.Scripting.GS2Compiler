namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal static class SyntaxErrorMessage
{
	public static string Format(string code, int line) => $"malformed input at line {line}: {LineText(code, line)}\n";

	private static string LineText(string code, int line)
	{
		var currentLine = 1;
		var start       = 0;
		while (currentLine < line && start < code.Length)
		{
			var next = code.IndexOf('\n', start);
			if (next < 0) return "";
			start = next + 1;
			currentLine++;
		}

		var end          = code.IndexOf('\n', start);
		if (end < 0) end = code.Length;
		if (end > start && code[end - 1] == '\r') end--;
		return code[start..end];
	}
}