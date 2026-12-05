using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using newrouter.services;

namespace newrouter.Tests;

public class A2AProxyServiceTests
{
    private sealed class Stub(Func<string, string> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var requestId = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.GetProperty("id").GetString()!;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer(requestId), Encoding.UTF8, "application/json")
            };
        }
    }

    private static A2AProxyService Proxy(Func<string, string> answer) =>
        new(new HttpClient(new Stub(answer)), new RouterTokenService(new ConfigurationBuilder().Build()));

    private static readonly JsonElement Payload = JsonSerializer.SerializeToElement(new { message = new { role = "user" } });

    [Fact]
    public async Task AJsonRpcAnswerToTheRequest_IsPassedOn()
    {
        var result = await Proxy(id => "{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"result\":{\"id\":\"t1\"}}")
            .SendMessageAsync("n", "http://n:1", Payload);
        Assert.Equal("t1", result.GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("""{"ok":true}""")]                                          // some internal service's JSON
    [InlineData("""{"jsonrpc":"2.0","id":"someone-else","result":{}}""")]   // answer to another request
    [InlineData("""{"jsonrpc":"2.0","result":{}}""")]                       // no id
    [InlineData("""[1,2,3]""")]
    [InlineData("""<html>not json</html>""")]
    public async Task AnythingElse_IsRefused(string body)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Proxy(_ => body).SendMessageAsync("n", "http://n:1", Payload));
    }
}
