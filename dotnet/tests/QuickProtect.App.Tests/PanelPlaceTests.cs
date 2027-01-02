using Avalonia;
using QuickProtect.App.Views;
using QuickProtect.Core.Models;
using Xunit;

namespace QuickProtect.App.Tests;

public class PanelPlaceTests
{
    private static readonly PixelRect Screen = new(0, 0, 1920, 1032);
    private readonly PanelPlace _place = new();

    private PixelPoint Resized(PixelPoint now, GridSize size) => _place.Resized(now, size, Screen);

    [Fact]
    public void A_panel_pushed_up_before_its_cameras_are_known_goes_back_down_with_them()
    {
        var (left, full, shaped) = (new PixelPoint(700, 520), new GridSize(900, 714), new GridSize(900, 500));
        var now = Resized(left, full);
        Assert.Equal(new PixelPoint(700, 318), now);
        Assert.Equal(left, _place.Chosen(now)); // what is saved meanwhile
        now = Resized(now, shaped);
        Assert.Equal(left, now);
        Assert.Equal(left, _place.Chosen(now));
    }

    [Fact]
    public void It_stays_pushed_as_far_as_it_still_has_to_be()
    {
        var left = new PixelPoint(700, 520);
        var now = Resized(Resized(left, new GridSize(900, 714)), new GridSize(900, 600));
        Assert.Equal(new PixelPoint(700, 432), now);
        Assert.Equal(left, Resized(now, new GridSize(900, 400)));
    }

    [Fact]
    public void A_panel_the_user_moved_or_sized_meanwhile_stays_there()
    {
        Resized(new PixelPoint(700, 520), new GridSize(900, 714));
        var moved = new PixelPoint(100, 50);
        Assert.Equal(moved, _place.Chosen(moved));
        Assert.Equal(moved, Resized(moved, new GridSize(900, 500)));

        var now = Resized(new PixelPoint(700, 520), new GridSize(900, 714));
        _place.Forget();
        Assert.Equal(now, _place.Chosen(now));
        Assert.Equal(now, Resized(now, new GridSize(900, 500)));
    }

    [Fact]
    public void A_place_past_the_left_or_top_edge_is_not_gone_back_to()
    {
        var now = Resized(new PixelPoint(-200, 520), new GridSize(900, 714));
        Assert.Equal(new PixelPoint(0, 318), now);
        Assert.Equal(new PixelPoint(0, 520), _place.Chosen(now));
        Assert.Equal(new PixelPoint(0, 520), Resized(now, new GridSize(900, 500)));
        Assert.Equal(new PixelPoint(30, 0), Resized(new PixelPoint(30, -5), new GridSize(900, 500)));
    }
}
