namespace TaskPlanner.Windows;

public sealed class ClientOptions
{
    public string ServerUrl { get; init; } = "http://127.0.0.1:8765";

    public string DataDirectory { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TaskPlanner",
        "WindowsClient");

    public static ClientOptions Parse(string[] args)
    {
        var server = "http://127.0.0.1:8765";
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TaskPlanner",
            "WindowsClient");
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--server" when i + 1 < args.Length:
                    server = args[++i];
                    break;
                case "--data-dir" when i + 1 < args.Length:
                    dataDirectory = args[++i];
                    break;
            }
        }
        return new ClientOptions { ServerUrl = server, DataDirectory = dataDirectory };
    }
}
