using System.Linq;
using Antlr4.Runtime;
using Preagonal.Scripting.GSAst;
using static Preagonal.Scripting.GS2Compiler.Parsing.ParserHelpers;

namespace Preagonal.Scripting.GS2Compiler.Parsing;

internal sealed partial class Gs1AstBuilder
{
	private Expr BuildBuiltInFunction(GS1Parser.Builtin_functionContext context)
	{
		if (context is not GS1Parser.BuiltInFunctionCallContext call) throw Failure(context);
		var args = call.expression().Select(BuildExpression).Select(TrimArgument).ToList();
		if (call.FUNCTION().GetText() == "playersays")
		{
			for (var i = 0; i < args.Count; ++i)
			{
				var text = call.expression(i).GetText().Trim();
				if (text.StartsWith('"'))
				{
					var lexer                                                                                    = new GS2Lexer(CharStreams.fromString(text));
					var literal                                                                                  = lexer.NextToken();
					if (literal.Type == GS2Lexer.STRING && lexer.NextToken().Type == TokenConstants.EOF) args[i] = new StringExpr(literal.Text);
					continue;
				}

				try
				{
					// Parentheses select expression lexing even for names shared with commands.
					var lexer    = new GS1Lexer(CharStreams.fromString("(" + text + ")"));
					var tokens   = new CommonTokenStream(lexer);
					var parser   = new GS1Parser(tokens);
					var listener = new ThrowingErrorListener();
					lexer.RemoveErrorListeners();
					parser.RemoveErrorListeners();
					lexer.AddErrorListener(listener);
					parser.AddErrorListener(listener);
					var expression = parser.expression();
					if (tokens.LA(1) != TokenConstants.EOF) continue;
					var terminals = tokens.GetTokens().Where(token => token.Channel == TokenConstants.DefaultChannel).ToArray();
					// Do not merge free-text words into a compound identifier.
					if (terminals.Zip(terminals.Skip(1)).Any(pair => pair.First.Type == GS1Lexer.IDENTIFIER && pair.Second.Type == GS1Lexer.IDENTIFIER)) continue;
					args[i] = BuildExpression(expression);
				}
				catch (ParseFailure)
				{
					// Unquoted phrases remain a supported local extension.
				}
			}
		}

		if (call.FUNCTION().GetText() == "strequals" && args.Count == 2)
		{
			return new BinaryExpr(args[0], "==", args[1]);
		}

		if (call.FUNCTION().GetText() == "hasweapon") return new BinaryExpr(new CallExpr("findweapon", args), "!=", new NullExpr());
		if (call.FUNCTION().GetText() == "strlen" && args.Count == 1) return new MethodCallExpr(args[0], "length", []) { IsGs1Embedded                      = true };
		if (call.FUNCTION().GetText() == "startswith" && args.Count == 2) return new MethodCallExpr(args[1], "starts", [AsString(args[0])]) { IsGs1Embedded = true };
		if (call.FUNCTION().GetText() == "strcontains" && args.Count == 2) return new CallExpr("contains", args);
		if (call.FUNCTION().GetText() == "indexof" && args.Count == 2) return new MethodCallExpr(args[1], "pos", [args[0]]) { IsGs1Embedded = true };
		if (call.FUNCTION().GetText() == "lindexof" && args.Count == 2) return new MethodCallExpr(new DynamicVarExpr(BuildText(call.expression(1))), "index", [args[0]]);
		if (call.FUNCTION().GetText() == "sarraylen" && args.Count == 1) return new CallExpr("arraylen", [new DynamicVarExpr(BuildText(call.expression(0)))]);
		var name = NormalizeBuiltInFunctionName(call.FUNCTION().GetText());
		return new CallExpr(name, args);
	}

	private static string NormalizeBuiltInFunctionName(string name) =>
		name switch
		{
			"hasweapon" => "findweapon",
			"onmapx"    => "getmapx",
			"onmapy"    => "getmapy",
			"imgwidth"  => "getimgwidth",
			"imgheight" => "getimgheight",
			"ascii"     => "getascii",
			"keycode"   => "getkeycode",
			_           => name,
		};
}