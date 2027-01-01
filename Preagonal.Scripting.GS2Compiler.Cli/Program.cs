using System;
using System.IO;

namespace Preagonal.Scripting.GS2Compiler.Cli;

internal static class Program
{
	private static int Main(string[] args)
	{
		var parsed = CommandLineArguments.Parse(args);
		if (parsed.Help)
		{
			Console.Write(CommandLineArguments.HelpText(AppDomain.CurrentDomain.FriendlyName));
			return 0;
		}

		if (parsed.Error.Length > 0)
		{
			Console.Error.WriteLine($"Error: {parsed.Error}");
			Console.Error.WriteLine("Use --help for usage information.");
			return 1;
		}

		var errors = 0;
		foreach (var input in parsed.Inputs)
			if (!Compile(input, parsed.Output, parsed.Verbose))
				errors++;
		return errors > 0 ? 1 : 0;
	}

	private static bool Compile(string input, string output, bool verbose)
	{
		if (!File.Exists(input))
		{
			Console.WriteLine(" -> [ERROR] File does not exist");
			return false;
		}

		if (verbose) Console.WriteLine($"Compiling file {input}");
		var response = Interface.CompileCode(File.ReadAllText(input), withHeader: false);
		if (!response.Success)
		{
			Console.WriteLine($" -> [ERROR] {response.ErrMsg}");
			return false;
		}

		var outPath = output.Length > 0 ? output : Path.ChangeExtension(input, ".gs2bc");
		var outDir  = Path.GetDirectoryName(outPath);
		if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
		File.WriteAllBytes(outPath, response.ByteCode);
		if (verbose) Console.WriteLine($" -> saved to {outPath}");
		else Console.WriteLine("Compilation successful");
		return true;
	}
}