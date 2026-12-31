# AISStream.NET
An aisstream.io-compatible client library for .NET

## Overview
AISStream.NET provides a memory-efficient client library originally designed for receiving AIS data from aisstream.io with support for:

- Custom bounding boxes (including global coverage)
- Filters for message types and MMSI numbers
- Automatic websocket reconnection
- Async processing for multiple concurrent readers

aisstream.io has shut down as of December 31st 2026. New keys can't be generated and existing ones no longer work. openwaters.io can act as a drop-in replacement and can be used with this library. Create an account at [openwaters.io/ais](https://openwaters.io/ais/) to generate a free token that can be used as an API key for use with this library.

### Usage
1. Install the package via [NuGet](https://www.nuget.org/packages/AISStream.NET)
2. Create an `AISEventReceiver` using your API key. Pass `AISEventReceiver.OpenWatersWebsocketUrl` to connect to the openwaters.io service 
3. Call `ConnectAsync` with your desired `AISSubscriptionRequestOptions`
4. Await events from the `EventStream`, retrieving the `AISEvent.Message` property for each event
5. Disconnect once finished using `DisconnectAsync`

> [!TIP]
> When connecting to `openwaters.io`, a default `User-Agent` header identifying `AISStream.NET` is sent automatically (to satisfy Open Waters' User-Agent policy). You can override it with your own app name, version, and contact info via the `userAgent` constructor parameter:
> ```csharp
> var client = new AISEventReceiver("your_api_key_here", AISEventReceiver.OpenWatersWebsocketUrl, userAgent: "my-app/1.0 (you@example.org)");
> ```

```csharp
public static class Program 
{
    public static async Task Main(string[] args)
    {
        // use a cancellation token to break out of the event loop
        // if used in a worker, this token would be cancelled in the StopAsync method
        using var cancellationTokenSource = new CancellationTokenSource();
        
        // create event receiver with api key
        var client = new AISEventReceiver("your_api_key_here", AISEventReceiver.OpenWatersWebsocketUrl);
        var options = new AISSubscriptionRequestOptions 
        {
            BoundingBoxes = [BoundingBox.FromBounds(minLatitude: 48.4, minLongitude: -6.0, maxLatitude: 51.2, maxLongitude: 2.0)],
            FiltersMessageType = [AISMessageType.PositionReport, AISMessageType.ShipStaticData]
        };
        
        // start connection and begin reading events
        await client.ConnectAsync(options);
    
        try
        {
            await foreach (var aisEvent in client.EventStream.ReadAllAsync(cancellationTokenSource.CancellationToken))
            {
                ProcessMessage(aisEvent);
            }
        }
        catch (OperationCancelledException) when (cancellationTokenSource.IsCancellationRequested)
        {
            // expected when cancelling
        }
        
        // disconnect when done
        await client.DisconnectAsync();
    }
    
    private static void ProcessMessage(AISEvent event) 
    {
        switch (event.Message)
        {
            case AISPositionReportMessage positionReport:
                Console.WriteLine($"Position report from MMSI {positionReport.MMSI}: Lat {positionReport.Latitude}, Lon {positionReport.Longitude}");
                break;
    
            case AISShipStaticDataMessage staticData:
                Console.WriteLine($"Static data from MMSI {staticData.MMSI}: Name {staticData.ShipName}, Type {staticData.ShipType}");
                break;
    
            default:
                Console.WriteLine($"Received other AIS message type: {event.Message.GetType().Name}");
                break;
        }
    }
}
```

### License
This project is licensed under the Apache-2.0 License. See [license.md](license.md) for more details.
