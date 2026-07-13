using PCRefresh.Shared;

namespace PCRefresh.AgentDesktop.AgentCore;

public sealed class PairingCodeService
{
    private readonly Random _random = new();
    private PairingCodeResponse _current;

    public PairingCodeService()
    {
        _current = Generate();
    }

    public PairingCodeResponse GetCurrent() => _current;
    public PairingCodeResponse Regenerate() => _current = Generate();
    public bool Verify(string code) => string.Equals(_current.PairingCode, code, StringComparison.Ordinal);

    private PairingCodeResponse Generate()
    {
        lock (_random)
        {
            return new PairingCodeResponse(_random.Next(0, 1_000_000).ToString("D6"), DateTimeOffset.Now);
        }
    }
}
