using System.Threading.Tasks;
using Soenneker.SignalR.Web.Client.Options;
using Soenneker.SignalR.Web.Client;

namespace Soenneker.SignalR.Web.Clients;

internal sealed class ClientEntry(SignalRWebClient client, SignalRWebClientOptions configuration)
{
    public SignalRWebClient Client { get; } = client;
    public SignalRWebClientOptions Configuration { get; } = configuration;
    public Task? Removal;
}
