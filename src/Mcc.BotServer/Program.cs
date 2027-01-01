using Mcc.BotServer.Protocol;

namespace Mcc.BotServer;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Any(a => a is "--help" or "-h" or "--help-short"))
        {
            Console.WriteLine("Mcc.BotServer - Slim multi-bot headless Minecraft daemon (UMPK)");
            Console.WriteLine("Usage: Mcc.BotServer [--port <port>] [--token <token>] [--version]");
            Console.WriteLine("Env:   MCC_BOT_CONTROL_PORT, MCC_BOT_CONTROL_TOKEN");
            return 0;
        }

        if (args.Any(a => a is "--version" or "-v"))
        {
            Console.WriteLine("Mcc.BotServer 0.1.0");
            return 0;
        }

        if (args.Any(a => a is "--self-check"))
        {
            Umpk.Protocol.Java.JavaVersion v = Umpk.Data.Java.JavaVersions.V26_3;
            int protocol = v.Version.Protocol;
            var reg = Umpk.Data.Java.JavaGameData.Registries(protocol);
            var shapes = Umpk.Data.Java.JavaGameData.BlockShapes(protocol);
            var interactions = Umpk.Data.Java.JavaGameData.BlockInteractionData(protocol);
            var geom = Umpk.Data.Java.JavaGameData.EntityGeometryData(protocol);
            Console.WriteLine($"Self-check OK: {v.Version.Name} (protocol {protocol}), items={reg.Items.Count}, shapes={shapes is not null}, interactions={interactions.HasData}, geom={geom is not null}");
            return 0;
        }

        int port = ParsePort(args);
        string token = ParseToken(args);

        using var shutdownCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { shutdownCts.Cancel(); }
            catch (ObjectDisposedException) { }
        };

        var config = new ControlDaemonConfig
        {
            Port = port,
            Token = token,
        };

        await using var daemon = new ControlDaemon(
            config,
            () =>
            {
                try { shutdownCts.Cancel(); }
                catch (ObjectDisposedException) { }
            },
            line => Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {line}"));

        try
        {
            daemon.Start();
            await Task.Delay(Timeout.Infinite, shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[BotServer] Fatal error: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] [BotServer] Shutting down cleanly...");
        return 0;
    }

    private static int ParsePort(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--port" or "-p" && i + 1 < args.Length && int.TryParse(args[i + 1], out int p))
                return Math.Clamp(p, 0, 65_535);
            if (args[i].StartsWith("--port=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(args[i]["--port=".Length..], out int eqPort))
                return Math.Clamp(eqPort, 0, 65_535);
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("MCC_BOT_CONTROL_PORT"), out int envPort))
            return Math.Clamp(envPort, 0, 65_535);

        return 25590;
    }

    private static string ParseToken(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--token" or "-t" && i + 1 < args.Length)
                return args[i + 1];
            if (args[i].StartsWith("--token=", StringComparison.OrdinalIgnoreCase))
                return args[i]["--token=".Length..];
        }

        return Environment.GetEnvironmentVariable("MCC_BOT_CONTROL_TOKEN") ?? string.Empty;
    }
}
