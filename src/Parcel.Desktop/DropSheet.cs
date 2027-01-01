using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Parcel.Core.Rooms;

namespace Parcel.Desktop;

/// <summary>
/// Lies over the whole window while files or folders are dragged across it, as long as there is a room: a large field for each place
/// they can go to, all in sight at once, as nobody can scroll with something in hand.
/// </summary>
sealed class DropSheet : Border
{
    readonly MainWindow window;
    readonly List<Field> fields = [];
    /// <summary>Leaving one control for another looks like leaving the window, until the next move.</summary>
    readonly DispatcherTimer left = new() { Interval = TimeSpan.FromMilliseconds(150) };

    public DropSheet(MainWindow window)
    {
        this.window = window;
        IsVisible = false;
        Background = Brush("Surface1");
        Padding = new Thickness(28, 24, 28, 28);
        left.Tick += (_, _) => Hide();
        DragDrop.SetAllowDrop(window, true);
        // Coming upon another control is told as entering it, and not as a move as well.
        foreach (var moved in new[] { DragDrop.DragEnterEvent, DragDrop.DragOverEvent })
            window.AddHandler(moved, (_, e) => { e.DragEffects = Over(e) is null ? DragDropEffects.None : DragDropEffects.Copy; e.Handled = true; });
        window.AddHandler(DragDrop.DragLeaveEvent, (_, _) => { if (IsVisible) left.Start(); });
        window.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            e.Handled = true;
            var field = Over(e);
            Hide();
            if (field is null || e.DataTransfer.TryGetFiles()?.Select(i => i.TryGetLocalPath()).OfType<string>().ToList() is not { Count: > 0 } paths) return;
            // There it can be seen how it goes.
            window.GoRoom();
            await field.Take(paths);
        });
    }

    /// <summary>Shows the fields, and gives the one under the pointer.</summary>
    Field? Over(DragEventArgs e)
    {
        left.Stop();
        if (window.Rooms.Room is not { } room || !e.DataTransfer.Contains(DataFormat.File)) { Hide(); return null; }
        if (!IsVisible)
        {
            Fill(room);
            IsVisible = true;
            window.UpdateLayout();
        }
        var at = fields.Find(f => new Rect(f.Bounds.Size).Contains(e.GetPosition(f)));
        foreach (var field in fields) field.Light(field == at);
        return at;
    }

    void Hide()
    {
        left.Stop();
        IsVisible = false;
    }

    void Fill(Room room)
    {
        fields.Clear();
        var peers = room.Peers;
        var people = new UniformGrid { ColumnSpacing = 12, RowSpacing = 12, Columns = peers.Length < 3 ? peers.Length + peers.Length / 2 : (int)Math.Ceiling(Math.Sqrt(peers.Length + 1)) };
        if (peers.Length > 1) Add(people, HomePage.Icon("IconRoom"), "모두에게", $"{peers.Length}명에게 바로 보내기", paths => room.OfferAsync(room.Peers, paths));
        foreach (var peer in peers) Add(people, RoomPage.Initial(peer.Name), peer.Name, "바로 보내기", paths => room.OfferAsync([peer], paths));
        var shelf = new Panel();
        Add(shelf, HomePage.Icon("IconServer"), "방에 올려 두기", $"방에 있는 누구나 {RoomPage.Text(window.KeepFor)} 동안 받을 수 있습니다", paths => room.LeaveAsync(paths, window.KeepFor));
        var title = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 16), Children = { new TextBlock { Classes = { "h2" }, Text = "어디로 보낼까요?" }, new TextBlock { Classes = { "small" }, Text = "원하는 칸에 놓으세요." } } };
        // Alone, there is only the one place.
        var grid = new Grid { RowDefinitions = new(peers.Length > 0 ? "Auto,2*,12,*" : "Auto,0,0,*"), Children = { title, people, shelf } };
        Grid.SetRow(people, 1);
        Grid.SetRow(shelf, 3);
        Child = grid;
    }

    void Add(Panel to, Control sign, string name, string does, Func<IReadOnlyCollection<string>, Task> take)
    {
        var field = new Field(sign, name, does, take);
        fields.Add(field);
        to.Children.Add(field);
    }

    static IBrush Brush(string name) => (IBrush)Application.Current!.FindResource(name)!;

    sealed class Field : Panel
    {
        readonly Rectangle edge = Dashed();
        public Func<IReadOnlyCollection<string>, Task> Take { get; }

        public Field(Control sign, string name, string does, Func<IReadOnlyCollection<string>, Task> take)
        {
            Take = take;
            AutomationProperties.SetName(this, name);
            Children.Add(edge);
            Children.Add(new StackPanel
            {
                Spacing = 4, Margin = new Thickness(12), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Border { Classes = { "letter" }, Child = sign, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 6) },
                    new TextBlock { Classes = { "h4" }, Text = name, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center },
                    new TextBlock { Classes = { "small", "wrap" }, Text = does, TextAlignment = TextAlignment.Center },
                },
            });
            Light(false);
        }

        public void Light(bool on) => (edge.Stroke, edge.Fill) = on ? (Brush("Primary"), Brush("PrimaryTint")) : (Brush("Faint"), Brush("Surface2"));
    }

    /// <summary>The look of a place to drop something.</summary>
    internal static Rectangle Dashed() => new() { RadiusX = 12, RadiusY = 12, StrokeThickness = 1.5, StrokeDashArray = [5, 4], Stroke = Brush("Faint") };
}
