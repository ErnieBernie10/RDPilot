using System;
using System.IO;
using RDPilot.Client.Services;

namespace RDPilot.Client.Tests;

/// <summary>Redirects app data to a temporary directory for the duration of a test.</summary>
internal sealed class TestConfigHome : IDisposable
{
    private readonly string? _previous;
    private readonly string _path;

    public TestConfigHome()
    {
        _previous = Environment.GetEnvironmentVariable(AppDataPaths.ConfigHomeEnvironmentVariable);
        _path = Path.Combine("C:\\Temp", "rdp-client-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_path);
        Environment.SetEnvironmentVariable(AppDataPaths.ConfigHomeEnvironmentVariable, _path);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppDataPaths.ConfigHomeEnvironmentVariable, _previous);
        if (Directory.Exists(_path))
        {
            Directory.Delete(_path, true);
        }
    }
}
