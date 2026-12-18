using System.Net.Http;
using System.Text;
using Xunit;

namespace PrintFlow.Tests;

public sealed class IppTests
{
    [Fact]
    public void CompletionRequiresUniqueSuccessfulMatchingJobAndOutput()
    {
        var id = Guid.NewGuid();
        byte[] response = [1, 1, 0, 0, 0, 0, 0, 1, 1];
        static byte[] Field(string text) => [0, (byte)text.Length, .. Encoding.ASCII.GetBytes(text)];
        byte[] Job(string reason, int count) => [2,
            0x42, .. Field("job-name"), .. Field(id.ToString("N")),
            0x23, .. Field("job-state"), 0, 4, 0, 0, 0, 9,
            0x44, .. Field("job-state-reasons"), .. Field(reason),
            0x21, .. Field("job-impressions-completed"), 0, 4, 0, 0, 0, (byte)count];
        const string success = "job-completed-successfully";
        var job = Job(success, 4);
        byte[] result = [.. response, .. job, 3];
        Assert.Equal(LiveJobState.Completed, Assert.Single(IppJobs.Read(result, 1, [id])).State);
        Assert.Empty(IppJobs.Read(result, 1, [Guid.NewGuid()]));
        Assert.Empty(IppJobs.Read(result, 2, [id]));
        Assert.Empty(IppJobs.Read([.. response, .. job, .. job, 3], 1, [id]));
        Assert.Empty(IppJobs.Read([.. response, .. Job(success, 0), 3], 1, [id]));
        Assert.Empty(IppJobs.Read([.. response, .. Job("queued-in-device", 4), 3], 1, [id]));
        var error = IppJobs.Read([.. response, .. Job("job-completed-with-errors", 4), 3], 1, [id]);
        Assert.Equal(LiveJobState.Stopped, Assert.Single(error).State);
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => throw new InvalidOperationException("Unexpected hardware query");
    }

    [Theory]
    [InlineData("USB001")]
    [InlineData("nul:")]
    [InlineData("IP_192.0.2.8")]
    public async Task NeverQueriesUnrelatedOrLocalPorts(string port)
    {
        using var client = new HttpClient(new NoNetwork());
        var ipp = new IppStatusProvider(client, new Dictionary<string, string> { ["A"] = "ipp://192.0.2.9/ipp/print" });
        Assert.Empty(await ipp.QueryAsync(new("A", null!, new(), PortName: port), [Guid.NewGuid()], default));
    }
}
