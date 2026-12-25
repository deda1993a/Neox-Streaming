using Neox.Shared;

namespace Neox.Server.Services;

/// <summary>Runs the OneDrive sign-in while the admin enters the code on Microsoft's page.</summary>
public sealed class OneDriveConnector(OneDriveAuth auth)
{
    private CancellationTokenSource? _running;

    public DeviceCode? Pending { get; private set; }
    public string? Error { get; private set; }

    public async Task StartAsync()
    {
        _running?.Cancel();
        Pending = null;
        Error = null;
        var cancel = _running = new CancellationTokenSource();
        var code = await auth.StartSignInAsync(cancel.Token);
        Pending = code;
        _ = Task.Run(async () =>
        {
            try { await auth.CompleteSignInAsync(code, cancel.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception e) { Error = e.Message; }
            if (Pending == code)
                Pending = null;
        });
    }

    public Task DisconnectAsync()
    {
        _running?.Cancel();
        Pending = null;
        return auth.SignOutAsync();
    }
}
