namespace PersonalPcAgent.Memory;

/// <summary>
/// Resolves user-scoped local storage directories outside the source repository (docs/04).
/// </summary>
public sealed class AppDataPaths
{
    public string RootDirectory { get; }
    public string DatabaseDirectory => Path.Combine(RootDirectory, "database");
    public string DatabasePath => Path.Combine(DatabaseDirectory, "agent.db");
    public string VaultDirectory => Path.Combine(RootDirectory, "vault");
    public string CacheDirectory => Path.Combine(RootDirectory, "cache");
    public string LogsDirectory => Path.Combine(RootDirectory, "logs");
    public string BackupsDirectory => Path.Combine(RootDirectory, "backups");
    public string SecretsDirectory => Path.Combine(RootDirectory, "secrets");

    public AppDataPaths(string? customRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(customRoot))
        {
            RootDirectory = Path.GetFullPath(customRoot);
            return;
        }

        var envOverride = Environment.GetEnvironmentVariable("PERSONAL_PC_AGENT_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            RootDirectory = Path.GetFullPath(envOverride);
            return;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        RootDirectory = Path.Combine(localAppData, "PersonalPcAgent");
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(DatabaseDirectory);
        Directory.CreateDirectory(VaultDirectory);
        Directory.CreateDirectory(Path.Combine(VaultDirectory, "profile"));
        Directory.CreateDirectory(Path.Combine(VaultDirectory, "workspaces"));
        Directory.CreateDirectory(Path.Combine(VaultDirectory, "sessions"));
        Directory.CreateDirectory(Path.Combine(VaultDirectory, "references"));
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(SecretsDirectory);
    }
}
