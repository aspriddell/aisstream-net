# AISStream.NET
An [aisstream.io](https://aisstream.io) client library for .NET

## Overview
AISStream.NET provides a memory-efficient client library for receiving AIS data from [aisstream.io](https://aisstream.io) with support for:

- Custom bounding boxes (including global coverage)
- Filters for message types and MMSI numbers
- Automatic websocket reconnection
- Async processing for multiple concurrent readers

### Usage
> [!NOTE]
> You will need an API key for the service you want to connect to:
> - **openwaters.io**: Create an account at [openwaters.io/ais](https://openwaters.io/ais/) to generate a free token.
> - **aisstream.io**: Obtain an API key by signing up on their website with a GitHub account.

1. Install the package via [NuGet](https://www.nuget.org/packages/AISStream.NET)
2. Create an `AISEventReceiver` using your API key (optionally passing `AISEventReceiver.OpenWatersWebsocketUrl`, `AISEventReceiver.AISStreamWebsocketUrl`, or a custom `Uri`; defaults to `AISEventReceiver.AISStreamWebsocketUrl`)
3. Call `ConnectAsync` with your desired `AISSubscriptionRequestOptions`
4. Await events from the `EventStream`, retrieving the `AISEvent.Message` property for each event
5. Disconnect once finished using `DisconnectAsync`

> [!TIP]
> When connecting to an `openwaters.io` endpoint, a default `User-Agent` header identifying `AISStream.NET` is sent automatically to satisfy Open Waters' User-Agent policy. You can override it with your own app name, version, and contact info via the `userAgent` constructor parameter:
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
        
        // create event receiver with api key (defaults to AISEventReceiver.AISStreamWebsocketUrl; pass AISEventReceiver.OpenWatersWebsocketUrl for openwaters.io)
        var client = new AISEventReceiver("your_api_key_here", AISEventReceiver.OpenWatersWebsocketUrl);
        var options = new AISSubscriptionRequestOptions 
        {
            BoundingBoxes = [BoundingBox.World],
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
