using System;
using System.Threading;
using System.Threading.Tasks;

namespace UsbSmartHub.Core;

/// <summary>
/// Timed switching sequences run on the host, shared by the desktop app, the
/// web API and the MCP server so a hub behaves the same whichever one asks.
/// </summary>
public static class PortSequences
{
    /// <summary>Identify blinks this channel: CH 1, index 0.</summary>
    public const int IdentifyChannel = 0;

    public const int DefaultIdentifyBlinks = 3;

    public const int MaxIdentifyBlinks = 10;

    /// <summary>How long each half of a blink lasts.</summary>
    public const int IdentifyHalfPeriodMs = 300;

    /// <summary>
    /// Blinks a channel by switching it away from its current state and back,
    /// <paramref name="blinks"/> times. A channel that was off flashes on; one
    /// that was on drops out briefly. It always ends as it started.
    /// </summary>
    /// <param name="setChannel">Switches the channel; called on the caller's context.</param>
    /// <param name="initiallyOn">The channel's state before the sequence.</param>
    public static async Task BlinkAsync(Action<bool> setChannel, bool initiallyOn, int blinks,
                                        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(setChannel);

        try
        {
            for (var i = 0; i < blinks; i++)
            {
                setChannel(!initiallyOn);
                await Task.Delay(IdentifyHalfPeriodMs, cancellationToken).ConfigureAwait(true);

                setChannel(initiallyOn);
                if (i < blinks - 1)
                {
                    await Task.Delay(IdentifyHalfPeriodMs, cancellationToken).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Never leave the channel flipped.
            setChannel(initiallyOn);
            throw;
        }
    }
}
