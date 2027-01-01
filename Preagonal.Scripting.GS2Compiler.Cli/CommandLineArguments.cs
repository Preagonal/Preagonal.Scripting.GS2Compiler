using System.Collections.Generic;

namespace Preagonal.Scripting.GS2Compiler.Cli;

internal sealed class CommandLineArguments
{
	public List<string> Inputs  { get; }              = [];
	public string       Output  { get; private set; } = "";
	public bool         Verbose { get; private set; }
	public bool         Help    { get; private set; }
	public string       Error   { get; private set; } = "";

	public static CommandLineArguments Parse(string[] args)
	{
		CommandLineArguments parsed = new();
		if (args.Length == 0)
		{
			parsed.Error = "No input file specified.";
			return parsed;
		}

		for (var i = 0; i < args.Length; i++)
		{
			var arg = args[i];
			if (arg is "-h" or "--help")
			{
				parsed.Help = true;
				return parsed;
			}

			if (arg is "-v" or "--verbose")
			{
				parsed.Verbose = true;
				continue;
			}

			if (arg is "-o" or "--output")
			{
				if (++i >= args.Length)
				{
					parsed.Error = "Missing output file after " + arg;
					return parsed;
				}

				parsed.Output = args[i];
				continue;
			}

			if (arg.StartsWith('-'))
			{
				parsed.Error = "Unknown option: " + arg;
				return parsed;
			}

			parsed.Inputs.Add(arg);
		}

		if (parsed.Inputs.Count == 2 && parsed.Output.Length == 0)
		{
			parsed.Output = parsed.Inputs[1];
			parsed.Inputs.RemoveAt(1);
		}

		if (parsed.Inputs.Count == 0) parsed.Error                            = "No input file specified";
		if (parsed.Inputs.Count > 1 && parsed.Output.Length > 0) parsed.Error = "Output file cannot be specified when processing multiple files";
		return parsed;
	}

	public static string HelpText(string program) =>
		$"""
		 GS2 Script Compiler

		 Usage:
		   {program} [OPTIONS] INPUT [OUTPUT]
		   {program} INPUT -o OUTPUT
		   {program} --help
		 """;
}