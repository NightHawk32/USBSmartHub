using System.Linq;
using UsbSmartHub.Service;
using Xunit;

namespace UsbSmartHub.Tests;

public class PowerCycleTests
{
    [Fact]
    public void Default_off_time_is_two_seconds()
    {
        Assert.Equal(2000, HubAccess.DefaultCycleOffMs);
    }

    [Fact]
    public void Cycle_switches_off_holds_then_on()
    {
        var hubs = new FakeHubAccess();
        hubs.Force(1, true);

        var result = hubs.CyclePort(FakeHubAccess.Serial, 1, 300);

        Assert.Equal([(1, false), (1, true)], hubs.Switches.Select(s => (s.Index, s.On)));
        var held = hubs.Switches[1].AtMs - hubs.Switches[0].AtMs;
        Assert.InRange(held, 290, 2000);
        Assert.True(result.Ports[1].On);
    }

    [Fact]
    public void Cycle_ends_on_even_when_the_port_was_off()
    {
        var hubs = new FakeHubAccess();

        var result = hubs.CyclePort(FakeHubAccess.Serial, 0, 100);

        Assert.True(result.Ports[0].On);
        Assert.True(hubs.IsOn(0));
    }

    [Fact]
    public void Cycle_leaves_other_ports_alone()
    {
        var hubs = new FakeHubAccess();
        hubs.Force(0, true);

        hubs.CyclePort(FakeHubAccess.Serial, 2, 100);

        Assert.All(hubs.Switches, s => Assert.Equal(2, s.Index));
        Assert.True(hubs.IsOn(0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    [InlineData(10_001)]
    public void Cycle_rejects_an_off_time_out_of_range(int offMs)
    {
        var hubs = new FakeHubAccess();

        var ex = Assert.Throws<HubRequestException>(() => hubs.CyclePort(FakeHubAccess.Serial, 0, offMs));

        Assert.Equal(400, ex.StatusCode);
        Assert.Empty(hubs.Switches);
    }

    [Fact]
    public void Cycle_gives_up_without_switching_on_when_the_port_never_went_off()
    {
        var hubs = new FakeHubAccess();
        hubs.Force(0, true);
        hubs.StuckOn.Add(0);

        var ex = Assert.Throws<HubRequestException>(() => hubs.CyclePort(FakeHubAccess.Serial, 0, 100));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal([(0, false)], hubs.Switches.Select(s => (s.Index, s.On)));
    }
}
