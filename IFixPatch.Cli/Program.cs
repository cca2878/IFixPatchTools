using System.CommandLine;
using IFixPatch.Cli;

return await CliProgram.RunAsync(args);

namespace IFixPatch.Cli
{
    public static class CliProgram
    {
        public static async Task<int> RunAsync(string[] args)
        {
            var exitCode = 0;

            void SetExit(int code) => exitCode = code;

            var root = new RootCommand("ifixpatch — InjectFix target inspection, patch analysis/decompilation/rebuilding, and C# source patching");
            root.AddCommand(TargetCommands.Build(SetExit));
            root.AddCommand(PatchCommands.Build(SetExit));
            root.AddCommand(SourceCommands.Build(SetExit));

            if (args.Length == 0 || args is ["help"])
                return await root.InvokeAsync(["--help"]);

            var parseExit = await root.InvokeAsync(args);
            return parseExit != 0 ? parseExit : exitCode;
        }

        internal static int Guard(Func<int> action, int validationExitCode = 1)
        {
            try { return action(); }
            catch (Exception error)
            {
                Console.Error.WriteLine("error: " + error.Message);
                if (Environment.GetEnvironmentVariable("IFIXPATCH_TRACE") == "1")
                    Console.Error.WriteLine(error);
                return error is InvalidDataException or FormatException or OverflowException or System.Text.Json.JsonException
                    ? validationExitCode
                    : 1;
            }
        }

        internal static async Task<int> GuardAsync(Func<Task<int>> action, int validationExitCode = 1)
        {
            try { return await action(); }
            catch (Exception error)
            {
                Console.Error.WriteLine("error: " + error.Message);
                if (Environment.GetEnvironmentVariable("IFIXPATCH_TRACE") == "1")
                    Console.Error.WriteLine(error);
                return error is InvalidDataException or FormatException or OverflowException or System.Text.Json.JsonException
                    ? validationExitCode
                    : 1;
            }
        }
    }
}
