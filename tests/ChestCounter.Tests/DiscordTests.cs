using System.Text.Json;
using ChestCounter.Engine;
using ChestCounter.Host;

namespace ChestCounter.Tests;

public sealed class DiscordTests
{
    [Fact]
    public void PresenceRespectsSelectedFieldsAndDoesNotClaimLiveChestCount()
    {
        var data = new OverlayData(123, 80, "combined", 12, 4, false, new(), "Player", "Friends", new(),
            Live: true, LastChests: 4, SquadCombined: 80);
        var settings = new DiscordSettings { ShowPersonal = false, ShowSession = true, ShowLastMatch = true, ShowSquad = true };
        using var activity = JsonDocument.Parse(JsonSerializer.Serialize(DiscordPresence.Activity(data, settings, "fr")));
        var root = activity.RootElement;
        Assert.Equal("Partie en cours", root.GetProperty("details").GetString());
        Assert.Equal("12 cette session · 4 dernière partie · Friends: 80", root.GetProperty("state").GetString());
        Assert.Equal("chest", root.GetProperty("assets").GetProperty("large_image").GetString());
    }

    [Fact]
    public void DiscordSettingsPersistAndDefaultToDisabled()
    {
        using var sandbox = new Sandbox();
        using var engine = sandbox.Engine();
        Assert.False(engine.Discord.Enabled);
        engine.UpdateSettings(new() { ["discord"] = JsonSerializer.SerializeToElement(new DiscordSettings { Enabled = true, ApplicationId = "123456789012345678", ShowSquad = false }) });
        Assert.True(engine.Discord.Enabled);
        Assert.Equal("123456789012345678", engine.Discord.ApplicationId);
        Assert.False(engine.Discord.ShowSquad);
    }
}
