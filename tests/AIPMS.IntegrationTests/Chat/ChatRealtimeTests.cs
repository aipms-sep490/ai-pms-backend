using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Features.Chat;
using AIPMS.Infrastructure.Identity;
using AIPMS.IntegrationTests.FinalSubmissions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AIPMS.IntegrationTests.Chat;

public sealed class ChatRealtimeTests(FinalSubmissionDraftDatabaseFixture fixture):IClassFixture<FinalSubmissionDraftDatabaseFixture>
{
    [Fact]
    public async Task Muted_socket_still_receives_sync_with_notification_suppressed_then_unmute_restores_it()
    {
        var s = await fixture.Seed(); await using var app = new Factory(fixture.ConnectionString);
        using var leader = app.CreateAuthenticatedClient(s.Users.Student); using var member = app.CreateAuthenticatedClient(s.MemberId);
        var opened = await leader.PostAsync($"/api/v1/chat/projects/{s.ProjectId}/conversation", null); opened.EnsureSuccessStatusCode();
        var c = (await opened.Content.ReadFromJsonAsync<ChatConversationDto>())!;
        using var socket = await Connect(app, member);
        (await member.PutAsJsonAsync($"/api/v1/chat/conversations/{c.Id}/mute", new ChatMuteRequest(DateTimeOffset.UtcNow.AddHours(1)))).EnsureSuccessStatusCode();
        (await leader.PostAsJsonAsync($"/api/v1/chat/conversations/{c.Id}/messages", new ChatSendRequest(Guid.NewGuid(), "muted sync"))).EnsureSuccessStatusCode();
        var muted = await Event(socket, "MessagesChanged"); Assert.False(muted.GetProperty("arguments")[0].GetProperty("shouldNotify").GetBoolean());
        (await member.PutAsJsonAsync($"/api/v1/chat/conversations/{c.Id}/mute", new ChatMuteRequest(null))).EnsureSuccessStatusCode();
        (await leader.PostAsJsonAsync($"/api/v1/chat/conversations/{c.Id}/messages", new ChatSendRequest(Guid.NewGuid(), "notify"))).EnsureSuccessStatusCode();
        var unmuted = await Event(socket, "MessagesChanged"); Assert.True(unmuted.GetProperty("arguments")[0].GetProperty("shouldNotify").GetBoolean());
        socket.Abort();
    }

    [Fact]
    public async Task Two_clients_receive_committed_hints_typing_presence_and_revocation()
    {
        var s=await fixture.Seed();await using var app=new Factory(fixture.ConnectionString);
        using var leader=app.CreateAuthenticatedClient(s.Users.Student);using var member=app.CreateAuthenticatedClient(s.MemberId);
        var opened=await leader.PostAsync($"/api/v1/chat/projects/{s.ProjectId}/conversation",null);opened.EnsureSuccessStatusCode();
        var conversation=(await opened.Content.ReadFromJsonAsync<ChatConversationDto>())!;
        using var a=await Connect(app,leader);using var b=await Connect(app,member);
        await Invoke(a,"WatchConversation",conversation.Id);await Event(a,"PresenceChanged");
        await Invoke(b,"WatchConversation",conversation.Id);await Event(b,"PresenceChanged");
        var sent=await leader.PostAsJsonAsync($"/api/v1/chat/conversations/{conversation.Id}/messages",new ChatSendRequest(Guid.NewGuid(),"Private text must not be in hub payload"));sent.EnsureSuccessStatusCode();
        var hint=await Event(b,"MessagesChanged");Assert.Equal(conversation.Id,hint.GetProperty("arguments")[0].GetProperty("conversationId").GetString());
        Assert.DoesNotContain("Private text",hint.GetRawText());
        await Invoke(a,"SetTyping",conversation.Id,true);
        var typing=await Event(b,"TypingChanged");Assert.True(typing.GetProperty("arguments")[0].GetProperty("isTyping").GetBoolean());
        await using(var db=fixture.CreateContext())
        {
            var row=db.TeamMembers.Single(m=>m.TeamId==s.TeamId&&m.UserId==s.MemberId);row.LeftAt=DateTime.UtcNow;await db.SaveChangesAsync();
        }
        await Invoke(b,"Ping");await Event(b,"AccessRevoked");
        Assert.Equal(HttpStatusCode.NotFound,(await member.GetAsync($"/api/v1/chat/conversations/{conversation.Id}/messages")).StatusCode);
        a.Abort();b.Abort();
    }

    [Fact]
    public async Task Hub_rejects_foreign_origin_and_does_not_accept_query_token_on_REST()
    {
        var s=await fixture.Seed();await using var app=new Factory(fixture.ConnectionString);using var client=app.CreateAuthenticatedClient(s.Users.Student);
        client.DefaultRequestHeaders.Add("Origin","https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsync("/hubs/chat/negotiate?negotiateVersion=1",null)).StatusCode);
        using var nullOriginClient=app.CreateAuthenticatedClient(s.Users.Student);
        nullOriginClient.DefaultRequestHeaders.TryAddWithoutValidation("Origin","null");
        Assert.Equal(HttpStatusCode.Forbidden,(await nullOriginClient.PostAsync("/hubs/chat/negotiate?negotiateVersion=1",null)).StatusCode);
        using var anonymous=app.CreateClient();
        var token=client.DefaultRequestHeaders.Authorization!.Parameter;
        Assert.Equal(HttpStatusCode.Unauthorized,(await anonymous.GetAsync("/api/v1/chat/conversations?access_token="+token)).StatusCode);
    }

    [Fact]
    public async Task Hub_allows_mobile_client_without_origin_when_authenticated_and_rejects_unauthenticated()
    {
        var s = await fixture.Seed();
        await using var app = new Factory(fixture.ConnectionString);
        using var mobileClient = app.CreateAuthenticatedClient(s.Users.Student);
        // No Origin header (native Flutter/Android/iOS client) + valid Bearer JWT => 200 OK negotiate.
        var negotiate = await mobileClient.PostAsync("/hubs/chat/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.OK, negotiate.StatusCode);

        using var anonymousMobile = app.CreateClient();
        // No Origin header + no JWT => 401 Unauthorized (never anonymous).
        var unauth = await anonymousMobile.PostAsync("/hubs/chat/negotiate?negotiateVersion=1", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
    }

    [Fact]
    public async Task Raw_websocket_without_origin_succeeds_for_authenticated_mobile_and_rejects_spoofed_origin_or_anonymous()
    {
        var s = await fixture.Seed();
        await using var app = new Factory(fixture.ConnectionString);
        using var mobileClient = app.CreateAuthenticatedClient(s.Users.Student);

        // 1. Positive (CL-18 / BUG-05): Raw WebSocket upgrade to /hubs/chat with Bearer JWT and NO Origin header -> 101 Switching Protocols + SignalR handshake {}
        var mobileWs = app.Server.CreateWebSocketClient();
        mobileWs.ConfigureRequest = req =>
        {
            req.Headers.Remove("Origin");
            req.Headers["Authorization"] = mobileClient.DefaultRequestHeaders.Authorization!.ToString();
        };
        using var socket = await mobileWs.ConnectAsync(new Uri("ws://localhost/hubs/chat"), CancellationToken.None);
        Assert.Equal(WebSocketState.Open, socket.State);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[4096];
        var handshake = await socket.ReceiveAsync(buffer, timeout.Token);
        Assert.StartsWith("{}", Encoding.UTF8.GetString(buffer, 0, handshake.Count));
        socket.Abort();

        // 2. Negative: Spoofed untrusted Origin on raw WebSocket -> rejected (403 Forbidden)
        var spoofedWs = app.Server.CreateWebSocketClient();
        spoofedWs.ConfigureRequest = req =>
        {
            req.Headers["Origin"] = "https://evil.example";
            req.Headers["Authorization"] = mobileClient.DefaultRequestHeaders.Authorization!.ToString();
        };
        var spoofedEx = await Assert.ThrowsAnyAsync<Exception>(() => spoofedWs.ConnectAsync(new Uri("ws://localhost/hubs/chat"), CancellationToken.None));
        Assert.Contains("403", spoofedEx.Message, StringComparison.Ordinal);

        // 3. Negative: Raw WebSocket without Origin AND without Bearer JWT -> rejected (401 Unauthorized)
        var anonWs = app.Server.CreateWebSocketClient();
        anonWs.ConfigureRequest = req => req.Headers.Remove("Origin");
        var anonEx = await Assert.ThrowsAnyAsync<Exception>(() => anonWs.ConnectAsync(new Uri("ws://localhost/hubs/chat"), CancellationToken.None));
        Assert.Contains("401", anonEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Password_change_invalidates_an_already_connected_socket()
    {
        var s=await fixture.Seed();await using var app=new Factory(fixture.ConnectionString);using var client=app.CreateAuthenticatedClient(s.Users.Student);
        using var socket=await Connect(app,client);
        await using(var db=fixture.CreateContext()) { (await db.Users.FindAsync(s.Users.Student))!.PasswordChangedAt=DateTime.UtcNow;await db.SaveChangesAsync(); }
        await Invoke(socket,"Ping");
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer=new byte[4096];
        try
        {
            var result=await socket.ReceiveAsync(buffer,timeout.Token);
            Assert.True(result.MessageType==WebSocketMessageType.Close || Encoding.UTF8.GetString(buffer,0,result.Count).Contains("\"type\":7",StringComparison.Ordinal));
        }
        catch(WebSocketException) { }
    }

    private static async Task<WebSocket> Connect(Factory app,HttpClient client)
    {
        var ws=app.Server.CreateWebSocketClient();
        ws.ConfigureRequest=r=> {r.Headers["Origin"]="http://localhost:5173";r.Headers["Authorization"]=client.DefaultRequestHeaders.Authorization!.ToString();};
        var socket=await ws.ConnectAsync(new Uri("ws://localhost/hubs/chat"),default);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"),WebSocketMessageType.Text,true,default);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer=new byte[4096];var result=await socket.ReceiveAsync(buffer,timeout.Token);
        Assert.StartsWith("{}",Encoding.UTF8.GetString(buffer,0,result.Count));return socket;
    }
    private static Task Invoke(WebSocket socket,string target,params object[] args)=>socket.SendAsync(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{type=1,target,arguments=args})+"\u001e"),WebSocketMessageType.Text,true,default);
    private static async Task<JsonElement> Event(WebSocket socket,string target)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));var buffer=new byte[16384];var text=new StringBuilder();
        while(true)
        {
            var result=await socket.ReceiveAsync(buffer,timeout.Token);
            if(result.MessageType==WebSocketMessageType.Close) throw new InvalidOperationException("Socket closed before "+target);
            text.Append(Encoding.UTF8.GetString(buffer,0,result.Count));if(!result.EndOfMessage) continue;
            var frames=text.ToString().Split('\u001e');text.Clear();text.Append(frames[^1]);
            foreach(var frame in frames[..^1])
            {
                using var json=JsonDocument.Parse(frame);
                if(json.RootElement.TryGetProperty("target",out var name)&&name.GetString()==target) return json.RootElement.Clone();
            }
        }
    }
    private sealed class Factory(string connection):AipmsWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_,c)=>c.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:DefaultConnection"]=connection,["Chat:Enabled"]="true",["Chat:RealtimeEnabled"]="true",["Chat:OutboxPollSeconds"]="1"}));
            builder.ConfigureServices(s=>{s.RemoveAll<IAccessTokenAccountValidator>();s.AddScoped<IAccessTokenAccountValidator,AccessTokenAccountValidator>();});
        }
    }
}
