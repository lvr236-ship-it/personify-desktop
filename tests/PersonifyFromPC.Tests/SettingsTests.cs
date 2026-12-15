using PersonifyFromPC.Core;

namespace PersonifyFromPC.Tests;

public class SettingsTests
{
    [Fact]
    public void Toggle_favorite_adds_then_removes_by_address()
    {
        var settings = new AppSettings();
        var room = new SavedRoom { Address = "AA:BB:CC:11:22:33", Name = "Bureau 1" };

        Assert.True(settings.ToggleFavorite(room));
        Assert.True(settings.IsFavorite("aa:bb:cc:11:22:33"));

        Assert.False(settings.ToggleFavorite(new SavedRoom { Address = "AA:BB:CC:11:22:33" }));
        Assert.False(settings.IsFavorite("AA:BB:CC:11:22:33"));
        Assert.Empty(settings.Favorites);
    }

    [Fact]
    public void Two_rooms_with_the_same_name_are_distinct_favorites()
    {
        var settings = new AppSettings();
        settings.ToggleFavorite(new SavedRoom { Address = "AA:BB:CC:11:22:33", Name = "Bureau 1" });
        settings.ToggleFavorite(new SavedRoom { Address = "AA:BB:CC:44:55:66", Name = "Bureau 1" });
        Assert.Equal(2, settings.Favorites.Count);
    }
}
