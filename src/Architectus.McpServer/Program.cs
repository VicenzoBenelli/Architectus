using System;
using System.Threading.Tasks;

namespace Architectus.McpServer
{
    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            var host = new McpServerHost();

            if (args != null && args.Length > 0)
            {
                string flag = args[0];
                if (string.Equals(flag, "--version", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"{host.ComponentName} {host.ProtocolVersion}");
                    return 0;
                }

                if (string.Equals(flag, "--health", StringComparison.OrdinalIgnoreCase))
                {
                    var status = host.GetStartupStatus();
                    Console.WriteLine($"component={host.ComponentName};protocol={status.ProtocolVersion};state={status.State}");
                    return 0;
                }
            }

            await host.RunAsync();
            return 0;
        }
    }
}
