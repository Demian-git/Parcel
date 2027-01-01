namespace Parcel.Desktop;

/// <summary>Every server with its ports.</summary>
public partial class PortsPage : Page
{
    readonly MainWindow window;
    readonly ServerCards cards;

    public PortsPage(MainWindow window)
    {
        this.window = window;
        (Title, Note) = ("포트", "서버의 포트를 이 PC의 localhost로 씁니다.");
        InitializeComponent();
        cards = new ServerCards(window, Servers, "포트 추가", server => new PortPage(window, server, null),
            server => string.Join(',', server.Forwards.Select(f => $"{f.Id}{f.Name} {f.Remote} {f.Local}")), server => server.Forwards.Select(f => new PortRow(window, server, f)));
        AddFirst.Click += (_, _) => window.Go(new ServerPage(window, null));
    }

    public PortsPage() : this(null!) { }

    public override void Refresh()
    {
        Empty.IsVisible = window.Drives.Settings.Servers.Count == 0;
        cards.Refresh();
    }
}
