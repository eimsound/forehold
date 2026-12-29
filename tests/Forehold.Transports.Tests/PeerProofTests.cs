using System.IO.Pipes;
using Forehold.Transports;
using Xunit;

public class PeerProofTests
{
    [Fact]
    public void MissingOrChangedProofIsNeverSubstituted()
    {
        var proof = new PeerProof("destination");
        Assert.Throws<UnauthorizedAccessException>(() => proof.Fingerprint());
        proof.Observe("ssh/first");
        var original = proof.Fingerprint();
        Assert.Throws<UnauthorizedAccessException>(() => proof.Observe("ssh/other"));
        Assert.Equal(original, proof.Fingerprint());
        var other = new PeerProof("another destination");
        other.Observe("ssh/first");
        Assert.NotEqual(original, other.Fingerprint());
    }

    [Fact]
    public async Task UnexpectedPipeProcessReceivesNoHttp()
    {
        var name = Guid.NewGuid().ToString("N");
        var endpoint = "npipe:////./pipe/" + name;
        var proof = new PeerProof(endpoint);
        proof.Observe("npipe/0/0");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => EngineTransport.NamedPipe(endpoint, proof));
            return;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var transport = EngineTransport.NamedPipe(endpoint, proof);
        using var client = new HttpClient(transport) { BaseAddress = transport.BaseAddress };
        var connected = server.WaitForConnectionAsync(ct);
        var request = client.PostAsync("never", null, ct);
        await connected;
        await Assert.ThrowsAsync<HttpRequestException>(() => request);
        Assert.Equal(0, await server.ReadAsync(new byte[1], ct));
    }
}
