// AISStream.NET - a high-performance aisstream.io client library for .NET
// Licensed under Apache-2.0 - see the license file for more information

using System.Globalization;
using AISStream.Coordinates;
using AISStream.Messages;

namespace AISStream.Example;

/// <summary>
/// Example program that uses openwaters.io to display position report updates in the English Channel.
/// <para>
/// To use, either execute with <c>dotnet run --project AISStream.Example -- [api key]</c> or set the <c>OPENWATERS_API_KEY</c> envvar.
/// </para>
/// </summary>
public static class Program
{
    public static async Task Main(string[] args)
    {
        var apiKey = args.FirstOrDefault() ?? Environment.GetEnvironmentVariable("OPENWATERS_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            await Console.Error.WriteLineAsync("No API key provided. Pass it as the first argument or set OPENWATERS_API_KEY.");
            return;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await using var client = new AISEventReceiver(apiKey, AISEventReceiver.OpenWatersWebsocketUrl);
        client.ConnectionStateChanged += newState =>
        {
            Console.WriteLine($"[connection] {newState}");
        };

        var options = new AISSubscriptionRequestOptions
        {
            BoundingBoxes =
            [
                // English Channel
                BoundingBox.FromBounds(minLatitude: 48.4, minLongitude: -6.0, maxLatitude: 51.2, maxLongitude: 2.0)
            ],
            FiltersMessageType =
            [
                AISMessageType.PositionReport,
                AISMessageType.StandardClassBPositionReport,
                AISMessageType.ExtendedClassBPositionReport
            ]
        };

        Console.WriteLine($"Connecting to {client.WebsocketUrl}... (Ctrl+C to stop)");
        await client.ConnectAsync(options, cts.Token);

        var received = 0;

        try
        {
            await foreach (var aisEvent in client.EventStream.ReadAllAsync(cts.Token))
            {
                if (aisEvent.Message is not PositionReportBase report)
                {
                    continue;
                }

                received++;

                var heading = report.TrueHeading == 511 ? "n/a" : $"{report.TrueHeading,3}°";
                var speed = report.SpeedOverGround >= 102.3 ? "n/a" : $"{report.SpeedOverGround,5:F1}kn";
                var status = report is PositionReport classA ? classA.NavigationalStatus.ToString() : "-";

                await Console.Out.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:HH:mm:ss} {aisEvent.MessageType,-28} MMSI {report.UserId,9} lat {report.Latitude,9:F5} lon {report.Longitude,10:F5} sog {speed} cog {report.CourseOverGround,5:F1}° hdg {heading} {status}"));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }

        Console.WriteLine($"Stopping... received {received} position reports.");
        await client.DisconnectAsync();
    }
}
