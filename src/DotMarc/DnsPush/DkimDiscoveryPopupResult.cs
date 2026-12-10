using System.Net;
using System.Text.Json;
using DotMarc.Components.Shared;

namespace DotMarc.DnsPush;

public static class DkimDiscoveryPopupResult
{
    public static IResult Close(DkimProviderDiscoveryResult result, string? pushId, AppTitle title)
    {
        if (pushId is null)
            return Results.Content($$"""
                <!DOCTYPE html>
                <html lang="en"><head><meta charset="utf-8"><title>{{WebUtility.HtmlEncode(title.With("dotMARC - DKIM discovery"))}}</title></head>
                <body><p>{{WebUtility.HtmlEncode(result.Error ?? "Discovery could not be completed.")}}</p>
                <p>Close this window and cancel discovery in dotMARC before starting again.</p></body></html>
                """, "text/html");
        var message = JsonSerializer.Serialize(new { dkimDiscovery = result, pushId }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return Results.Content($$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><title>{{WebUtility.HtmlEncode(title.With("dotMARC - DKIM discovery"))}}</title></head>
            <body><p>Return to dotMARC to see the DKIM discovery result. You can close this window.</p>
            <script>
            const result = {{message}};
            try {
                const channel = new BroadcastChannel("dotmarc-dkim-discovery");
                channel.postMessage(result);
                channel.close();
            } catch (error) {}
            if (window.opener) window.opener.postMessage(result, window.location.origin);
            window.close();
            </script></body></html>
            """, "text/html");
    }
}
