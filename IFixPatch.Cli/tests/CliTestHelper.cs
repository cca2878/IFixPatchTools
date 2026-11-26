using IFixPatch.Cli;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace IFixPatch.Cli.Tests;

internal static class CliTestHelper
{
    public static async Task<(int ExitCode, string Output, string Error)> Invoke(params string[] args)
    {
        var previousOutput = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var exitCode = await CliProgram.RunAsync(args);
            return (exitCode, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
    }
}
