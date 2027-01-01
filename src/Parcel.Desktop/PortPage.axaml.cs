using Avalonia.Controls;
using Avalonia.Interactivity;
using Parcel.Core;

namespace Parcel.Desktop;

/// <summary>A port of the server that is to answer on this PC as localhost.</summary>
public partial class PortPage : Page
{
    readonly MainWindow window;
    readonly Server server;
    readonly Forward? old;
    readonly CancellationTokenSource gone = new();

    public PortPage(MainWindow window, Server server, Forward? old)
    {
        (this.window, this.server, this.old) = (window, server, old);
        (Title, Note) = (old is null ? "포트 추가" : TitleOf(old), server.Title);
        InitializeComponent();
        (Remote.Text, Local.Text, PortName.Text) = (old?.Remote.ToString(), old?.Local.ToString(), old?.Name);
        Save.Content = old is null ? "포트 연결하기" : "저장";
        Remove.IsVisible = old is not null;
        Remote.TextChanged += (_, _) => Say();
        Local.TextChanged += (_, _) => Say();
        Find.Click += FindAsync;
        DetachedFromVisualTree += (_, _) => gone.Cancel();
        Cancel.Click += (_, _) => window.GoPorts();
        Save.Click += SaveAsync;
        // Nothing is lost that two numbers do not bring back, so it asks no second time.
        Remove.Click += async (_, _) => { Remove.IsEnabled = false; await window.Drives.RemoveAsync(server, old!); window.GoPorts(); };
        Say();
    }

    public PortPage() : this(null!, null!, null) { }

    public static string TitleOf(Forward forward) => forward.Name.Length > 0 ? forward.Name : $"포트 {forward.Remote}";

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (old is null) Remote.Focus();
    }

    /// <summary>Zero when it is no port.</summary>
    static int Number(string? text) => int.TryParse(text?.Trim(), out var port) && port is > 0 and <= 65535 ? port : 0;
    bool SameHere => string.IsNullOrWhiteSpace(Local.Text);

    void Say()
    {
        Problem.IsVisible = false;
        var (there, here) = (Number(Remote.Text), SameHere ? Number(Remote.Text) : Number(Local.Text));
        Says.Text = there > 0 && here > 0
            ? $"이 PC에서 localhost:{here}로 접속하면 서버의 {there}번 포트로 이어집니다."
            : "이 PC에서 localhost로 접속하면 SSH를 거쳐 서버의 포트로 이어집니다.";
    }

    /// <summary>Lists what can be had. Only when asked, as the server has to be tried for it.</summary>
    async void FindAsync(object? sender, RoutedEventArgs e)
    {
        Find.IsEnabled = false;
        FoundCard.IsVisible = true;
        Found.Children.Clear();
        Found.Children.Add(DrivePage.Say("찾는 중"));
        PortList list;
        try { list = await OpenPorts.FindAsync(server, gone.Token); }
        catch (OperationCanceledException) { return; }
        if (gone.IsCancellationRequested) return;
        Find.IsEnabled = true;
        Found.Children.Clear();
        foreach (var port in list.Ports)
        {
            var there = server.Forwards.Any(f => f.Id != old?.Id && f.Remote == port.Port) ? "이미 추가함" : "";
            Found.Children.Add(DrivePage.Row("IconPort", string.Join("  ·  ", new[] { port.Port.ToString(), port.Name, there }.Where(t => t.Length > 0)), () =>
            {
                Remote.Text = port.Port.ToString();
                return Task.CompletedTask;
            }));
        }
        if (list.Trouble is { } trouble) Found.Children.Add(DrivePage.Say(trouble.Text));
        else if (list.Ports.Count + list.Forbidden.Count == 0) Found.Children.Add(DrivePage.Say("쓸 수 있는 포트를 찾지 못했습니다."));
        else if (list.Ports.Count == 0) Found.Children.Add(DrivePage.Say("서버가 SSH 포트 전달을 막아 두었습니다. 서버의 sshd_config에서 AllowTcpForwarding을 확인하세요."));
        else if (list.Forbidden.Count > 0) Found.Children.Add(DrivePage.Say($"서버가 SSH 전달을 막아 둔 포트 {list.Forbidden.Count}개는 뺐습니다."));
    }

    async void SaveAsync(object? sender, RoutedEventArgs e)
    {
        var (there, here) = (Number(Remote.Text), SameHere ? Number(Remote.Text) : Number(Local.Text));
        if (there == 0) { Tell("서버의 포트를 1부터 65535까지의 숫자로 입력하세요."); return; }
        if (here == 0) { Tell("이 PC의 포트는 1부터 65535까지의 숫자입니다."); return; }
        if (window.Drives.Settings.Servers.SelectMany(s => s.Forwards).FirstOrDefault(f => f.Id != old?.Id && f.Local == here) is { } other)
        { Tell($"이 PC의 {here}번 포트는 “{TitleOf(other)}”에서 쓰고 있습니다. 이 PC의 포트에 다른 번호를 넣으세요."); return; }
        if (here != old?.Local && ForwardMount.Taken(here)) { Tell($"이 PC의 {here}번 포트는 다른 프로그램이 쓰고 있습니다. 이 PC의 포트에 다른 번호를 넣으세요."); return; }
        Save.IsEnabled = false;
        await window.Drives.PutAsync(server, new Forward { Id = old?.Id ?? new Forward().Id, Name = PortName.Text?.Trim() ?? "", Remote = there, Local = here });
        window.GoPorts();
    }

    void Tell(string text)
    {
        ProblemText.Text = text;
        Problem.IsVisible = true;
        Problem.BringIntoView();
    }
}
