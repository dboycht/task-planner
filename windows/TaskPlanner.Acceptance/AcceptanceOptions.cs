using TaskPlanner.Sync;

namespace TaskPlanner.Acceptance;

public sealed class AcceptanceOptions
{
    public string ServerUrl { get; init; } = "http://127.0.0.1:8765";
    public string Account { get; init; } = "alice";
    public string OtherAccount { get; init; } = "bob";
    public string Password { get; init; } = "";
    public string WorkDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "task-planner-acceptance");

    public static AcceptanceOptions Parse(string[] args)
    {
        var server = "http://127.0.0.1:8765";
        var account = "alice";
        var otherAccount = "bob";
        var password = "";
        var workDirectory = Path.Combine(Path.GetTempPath(), "task-planner-acceptance");

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--server" when i + 1 < args.Length:
                    server = args[++i];
                    break;
                case "--account" when i + 1 < args.Length:
                    account = args[++i];
                    break;
                case "--other-account" when i + 1 < args.Length:
                    otherAccount = args[++i];
                    break;
                case "--password" when i + 1 < args.Length:
                    password = args[++i];
                    break;
                case "--work-dir" when i + 1 < args.Length:
                    workDirectory = args[++i];
                    break;
            }
        }

        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("缺少 --password");
        }
        return new AcceptanceOptions
        {
            ServerUrl = server,
            Account = account,
            OtherAccount = otherAccount,
            Password = password,
            WorkDirectory = workDirectory,
        };
    }
}
