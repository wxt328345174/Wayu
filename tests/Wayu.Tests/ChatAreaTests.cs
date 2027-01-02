namespace Wayu.Tests;

public class ChatAreaTests
{
    static readonly Region Box = new(40, 300, 320, 170);

    [Theory]
    [InlineData(400, 250, 100, 100)]
    [InlineData(100, 100, 400, 250)]
    [InlineData(100, 250, 400, 100)]
    [InlineData(400, 100, 100, 250)]
    public void DrawsInAnyDirectionFromOutsideTheOldArea(int x, int y, int endX, int endY)
    {
        var hit = AreaDrag.Hit(Box, x, y, 7);
        Assert.Equal(Grip.Draw, hit);
        Assert.Equal(new Region(100, 100, 300, 150), new AreaDrag(Box, hit, x, y).At(endX, endY, 1280, 720));
    }

    [Theory]
    [InlineData(40, 300, 50, 320, 310, 150)]
    [InlineData(200, 300, 40, 320, 320, 150)]
    [InlineData(360, 300, 40, 320, 330, 150)]
    [InlineData(360, 400, 40, 300, 330, 170)]
    [InlineData(360, 470, 40, 300, 330, 190)]
    [InlineData(200, 470, 40, 300, 320, 190)]
    [InlineData(40, 470, 50, 300, 310, 190)]
    [InlineData(40, 400, 50, 300, 310, 170)]
    public void DraggingAGripKeepsOppositeEdgesFixed(int x, int y, int left, int top, int width, int height)
    {
        var drag = new AreaDrag(Box, AreaDrag.Hit(Box, x, y, 7), x, y);
        Assert.Equal(new Region(left, top, width, height), drag.At(x + 10, y + 20, 1280, 720));
    }

    [Fact]
    public void MovingAndDrawingStayInsideTheDisplay()
    {
        var drag = new AreaDrag(Box, AreaDrag.Hit(Box, 100, 400, 7), 100, 400);
        Assert.Equal(Grip.Move, drag.Part);
        Assert.Equal(Box with { X = 0, Y = 0 }, drag.At(-10, -20, 1280, 720));
        Assert.Equal(Box with { X = 960, Y = 550 }, drag.At(2000, 1500, 1280, 720));
        Assert.Equal(Box, drag.At(100, 400, 1280, 720));
        Assert.Equal(Grip.Move, AreaDrag.Hit(new(100, 10, 100, 16), 150, 18, 14));
        var draw = new AreaDrag(Box, Grip.Draw, 400, 200);
        Assert.Equal(new Region(0, 200, 400, 520), draw.At(-500, 1500, 1280, 720));
        var resize = new AreaDrag(Box, Grip.Left | Grip.Bottom, 40, 470);
        Assert.Equal(new Region(0, 300, 360, 420), resize.At(-10, 800, 1280, 720));
        Assert.True(resize.At(1000, 20, 1280, 720).Within(1280, 720));
    }
}

public partial class WindowsTests
{
    [Fact]
    public Task HotkeyCalibrationUsesCursorDisplay()=>ui.RunAsync(_=>
    {
        var owner=new System.Windows.Window();
        try
        {
            var expected=System.Windows.Forms.Screen.FromPoint(System.Windows.Forms.Cursor.Position);
            Assert.Equal(expected.DeviceName,Calibration.ResolveScreen(owner,new(){ChatDisplay="missing"},true).DeviceName);
        }
        finally{owner.Close();}
    },15);
}
