namespace TaskPlanner.Windows;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var options = ClientOptions.Parse(args);
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(options));
    }
}
