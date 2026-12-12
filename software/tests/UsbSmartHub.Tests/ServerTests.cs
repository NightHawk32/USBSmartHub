using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using UsbSmartHub.Service;
using Xunit;

namespace UsbSmartHub.Tests;

/// <summary>Drives the real Web API and MCP server over loopback HTTP.</summary>
public sealed class ServerTests : IDisposable
{
    private readonly FakeHubAccess _hubs = new();
    private readonly WebApiServer _api;
    private readonly McpServer _mcp;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public ServerTests()
    {
        _api = new WebApiServer(_hubs);
        _mcp = new McpServer(_hubs);
        Assert.True(_api.Start(FreePort()), _api.LastError);
        Assert.True(_mcp.Start(FreePort()), _mcp.LastError);
    }

    public void Dispose()
    {
        _api.Dispose();
        _mcp.Dispose();
        _http.Dispose();
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Post(string url, string json)
    {
        using var response = await _http.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task Rest_cycle_route_cycles_the_port()
    {
        _hubs.Force(2, true);

        var (status, body) = await Post($"{_api.BaseUrl}/api/hubs/default/ports/3/cycle", "{\"offMs\": 150}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("port").GetProperty("on").GetBoolean());
        Assert.Equal([(2, false), (2, true)], _hubs.Switches.Select(s => (s.Index, s.On)));
    }

    [Fact]
    public async Task Rest_cycle_rejects_a_bad_off_time()
    {
        var (status, _) = await Post($"{_api.BaseUrl}/api/hubs/default/ports/1/cycle", "{\"offMs\": 50}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(_hubs.Switches);
    }

    [Fact]
    public async Task Rest_identify_blinks_port_1()
    {
        var (status, body) = await Post($"{_api.BaseUrl}/api/hubs/default/identify", "{\"blinks\": 2}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, body.GetProperty("blinks").GetInt32());
        Assert.Equal([true, false, true, false], _hubs.Switches.Select(s => s.On));
        Assert.All(_hubs.Switches, s => Assert.Equal(0, s.Index));
    }

    [Fact]
    public async Task Mcp_lists_the_new_tools()
    {
        var (_, body) = await Post(_mcp.Endpoint, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}");

        var tools = body.GetProperty("result").GetProperty("tools").EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t);

        Assert.Contains("power_cycle_port", tools.Keys);
        var schema = tools["power_cycle_port"].GetProperty("inputSchema").GetProperty("properties");
        Assert.True(schema.TryGetProperty("off_ms", out _));

        var identify = tools["identify_hub"].GetProperty("inputSchema").GetProperty("properties");
        Assert.True(identify.TryGetProperty("blinks", out _));
    }

    [Fact]
    public async Task Mcp_power_cycle_port_cycles_the_port()
    {
        var (_, body) = await Post(_mcp.Endpoint,
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\","
            + "\"params\":{\"name\":\"power_cycle_port\",\"arguments\":{\"port\":2,\"off_ms\":120}}}");

        var result = body.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean());
        Assert.True(result.GetProperty("structuredContent").GetProperty("port").GetProperty("on").GetBoolean());
        Assert.Equal([(1, false), (1, true)], _hubs.Switches.Select(s => (s.Index, s.On)));
    }

    [Fact]
    public async Task Mcp_identify_hub_blinks_port_1()
    {
        _hubs.Force(0, true);

        var (_, body) = await Post(_mcp.Endpoint,
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\","
            + "\"params\":{\"name\":\"identify_hub\",\"arguments\":{\"blinks\":1}}}");

        Assert.False(body.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal([false, true], _hubs.Switches.Select(s => s.On));
        Assert.True(_hubs.IsOn(0));
    }
}
