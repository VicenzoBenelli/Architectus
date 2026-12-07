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
                    var status = await host.GetHealthAsync();
                    Console.WriteLine($"component={status.Component};protocol={status.ProtocolVersion};state={status.RevitBridgeState}");
                    return 0;
                }
            }

            await host.RunAsync();
            return 0;
        }
    }
}
