using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UsbSmartHub.Core;
using UsbSmartHub.Service;
using Xunit;

namespace UsbSmartHub.Tests;

public class IdentifyTests
{
    [Fact]
    public void Identify_blinks_port_1_on_from_off_and_leaves_it_off()
    {
        var hubs = new FakeHubAccess();

        var result = hubs.IdentifyByBlinking(FakeHubAccess.Serial, 3);

        Assert.All(hubs.Switches, s => Assert.Equal(0, s.Index));
        Assert.Equal([true, false, true, false, true, false], hubs.Switches.Select(s => s.On));
        Assert.False(result.Ports[0].On);
    }

    [Fact]
    public void Identify_drops_port_1_out_when_it_was_on_and_leaves_it_on()
    {
        var hubs = new FakeHubAccess();
        hubs.Force(0, true);

        var result = hubs.IdentifyByBlinking(FakeHubAccess.Serial, 2);

        Assert.Equal([false, true, false, true], hubs.Switches.Select(s => s.On));
        Assert.True(result.Ports[0].On);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public void Identify_rejects_a_blink_count_out_of_range(int blinks)
    {
        var hubs = new FakeHubAccess();

        var ex = Assert.Throws<HubRequestException>(() => hubs.IdentifyByBlinking(FakeHubAccess.Serial, blinks));

        Assert.Equal(400, ex.StatusCode);
        Assert.Empty(hubs.Switches);
    }

    [Fact]
    public async Task Blink_restores_the_channel_when_cancelled()
    {
        var states = new List<bool>();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PortSequences.BlinkAsync(states.Add, initiallyOn: false, blinks: 5, cts.Token));

        Assert.False(states[^1]);
    }
}
