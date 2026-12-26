using System.CommandLine;
using System.CommandLine.Help;

namespace RulesMSBuild;

internal static class CliHost
{
    internal static readonly ParserConfiguration Parser = new()
    {
        ResponseFileTokenReplacer = null,
        EnablePosixBundling = false
    };

    internal static readonly InvocationConfiguration Invocation = new()
    {
        EnableDefaultExceptionHandler = false
    };

    internal static RootCommand CreateRoot(string description)
    {
        var root = new RootCommand(description);
        foreach (var option in root.Options)
        {
            option.Recursive = false;
        }
        return root;
    }

    internal static Command CreateCommand(string name, string description, bool passthrough = false)
    {
        var command = new Command(name, description)
        {
            TreatUnmatchedTokensAsErrors = !passthrough
        };
        if (!passthrough)
        {
            command.Options.Add(new HelpOption());
        }
        return command;
    }

    internal static void RejectUnknownOptions(Argument<string[]> argument, string errorPrefix = "Unknown or incomplete option: ")
    {
        argument.Validators.Add(result =>
        {
            foreach (var token in result.Tokens)
            {
                if (token.Value.StartsWith("--", StringComparison.Ordinal))
                {
                    result.AddError(errorPrefix + token.Value);
                }
            }
        });
    }

    internal static async Task<int> RunAsync(RootCommand root, string[] args)
    {
        try
        {
            return await root.Parse(args, Parser).InvokeAsync(Invocation);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    internal static int Run(RootCommand root, string[] args)
    {
        try
        {
            return root.Parse(args, Parser).Invoke(Invocation);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }
}
