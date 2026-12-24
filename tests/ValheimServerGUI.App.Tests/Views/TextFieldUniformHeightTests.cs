using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ValheimServerGUI.App.Controls;
using Xunit;

namespace ValheimServerGUI.App.Tests.Views;

// Every field's text box is the same height, whether it stands alone or is joined to end-cap buttons, and the
// end-caps are exactly as tall as the box they are joined to.
public class TextFieldUniformHeightTests
{
    private static void Realize(Control field)
    {
        var window = new Window { Width = 400, Height = 200, Content = field };
        window.Show();
        Dispatcher.UIThread.RunJobs();
    }

    private static TextBox Box(Control field) =>
        field.GetVisualDescendants().OfType<TextBox>().First();

    private static Button[] Buttons(Control field) =>
        field.GetVisualDescendants().OfType<Button>().Where(b => b.IsVisible).ToArray();

    [AvaloniaFact]
    public void Input_boxes_are_uniform_height_with_or_without_end_caps()
    {
        var plainField = new TextFormField { LabelText = "Name", Value = "x" };
        var iconCapsField = new TextFormField { LabelText = "Password", Value = "x" };
        iconCapsField.EndCaps.Add(new CopyButton());
        iconCapsField.EndCaps.Add(new OpenButton());
        var filenameField = new FilenameFormField { LabelText = "Exe", Value = "x", ShowOpenFolder = true };

        Realize(plainField);
        Realize(iconCapsField);
        Realize(filenameField);

        var plainHeight = Box(plainField).Bounds.Height;
        Assert.True(plainHeight > 0);

        foreach (var field in new Control[] { iconCapsField, filenameField })
        {
            Assert.Equal(plainHeight, Box(field).Bounds.Height);
            var caps = Buttons(field);
            Assert.Equal(2, caps.Length);
            Assert.All(caps, b => Assert.Equal(plainHeight, b.Bounds.Height));
        }
        Assert.Equal(Box(plainField).Padding, Box(filenameField).Padding); // same inner text inset
    }
}
