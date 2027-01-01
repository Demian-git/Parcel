using System.Text.RegularExpressions;

namespace Parcel.Core;

public enum TroubleKind { Other, Unreachable, HostKeyChanged, KeyRefused, KeyFile, Passphrase, Folder, Letter, WinFsp, Port }

/// <summary>What went wrong, in words the user can act on. <paramref name="Raw"/> is rclone's own line.</summary>
public sealed partial record Trouble(TroubleKind Kind, string Text, string Raw = "")
{
    /// <summary>Waiting may help: the server or the network can come back.</summary>
    public bool Passing => Kind is TroubleKind.Unreachable or TroubleKind.Other;

    static readonly (string Sign, TroubleKind Kind, string Text)[] Signs =
    [
        ("host key mismatch", TroubleKind.HostKeyChanged, "서버의 열쇠가 전과 다릅니다. 서버를 다시 설치한 것이 아니라면 연결하지 마세요."),
        ("passphrase protected", TroubleKind.Passphrase, "이 비밀키에는 암호가 걸려 있습니다. 키 암호를 입력하세요."),
        ("decryption password incorrect", TroubleKind.Passphrase, "키 암호가 맞지 않습니다."),
        ("failed to read private key file", TroubleKind.KeyFile, "비밀키 파일을 읽지 못했습니다."),
        ("failed to parse private key file", TroubleKind.KeyFile, "OpenSSH 형식의 비밀키가 아닙니다. PuTTY 키(.ppk)는 PuTTYgen에서 OpenSSH 키로 내보내세요."),
        ("unable to authenticate", TroubleKind.KeyRefused, "서버가 이 키를 받아 주지 않았습니다. 사용자 이름을 확인하고, 공개키를 서버의 ~/.ssh/authorized_keys에 넣으세요."),
        ("no such host", TroubleKind.Unreachable, "그런 주소의 서버를 찾지 못했습니다."),
        ("connection refused", TroubleKind.Unreachable, "서버에 닿았지만 SSH가 열려 있지 않습니다. 포트를 확인하세요."),
        ("actively refused", TroubleKind.Unreachable, "서버에 닿았지만 SSH가 열려 있지 않습니다. 포트를 확인하세요."),
        ("i/o timeout", TroubleKind.Unreachable, "서버가 대답하지 않습니다."),
        ("deadline exceeded", TroubleKind.Unreachable, "서버가 대답하지 않습니다."),
        ("did not properly respond", TroubleKind.Unreachable, "서버가 대답하지 않습니다."),
        ("no route to host", TroubleKind.Unreachable, "서버까지 가는 길이 없습니다. 네트워크를 확인하세요."),
        ("unreachable", TroubleKind.Unreachable, "서버까지 가는 길이 없습니다. 네트워크를 확인하세요."),
        ("connection reset", TroubleKind.Unreachable, "서버와의 연결이 끊겼습니다."),
        ("forcibly closed", TroubleKind.Unreachable, "서버와의 연결이 끊겼습니다."),
        ("couldn't initialise SFTP", TroubleKind.Other, "이 서버는 SFTP를 제공하지 않습니다."),
        ("couldn't connect SSH", TroubleKind.Unreachable, "서버에 연결하지 못했습니다."),
        ("directory not found", TroubleKind.Folder, "서버에 그 폴더가 없습니다."),
        ("is a file not a directory", TroubleKind.Folder, "폴더가 아니라 파일입니다."),
        ("permission denied", TroubleKind.Folder, "그 폴더를 볼 권한이 없습니다."),
        ("cannot find winfsp", TroubleKind.WinFsp, "드라이브를 만드는 데 필요한 WinFsp가 없습니다."),
        ("mountpoint path already exists", TroubleKind.Letter, "그 드라이브 문자는 다른 곳에서 쓰고 있습니다."),
    ];

    /// <summary>Null when the text holds nothing known.</summary>
    public static Trouble? Find(string output)
    {
        foreach (var (sign, kind, text) in Signs)
            foreach (var line in output.Split('\n'))
                if (line.Contains(sign, StringComparison.OrdinalIgnoreCase)) return new Trouble(kind, text, Bare(line));
        return null;
    }

    /// <summary>Without the date and level rclone puts before it.</summary>
    static string Bare(string line) => Prefix().Replace(line, "").Trim();

    [GeneratedRegex(@"^\d{4}/\d\d/\d\d \d\d:\d\d:\d\d (\w+\s*: )?")]
    private static partial Regex Prefix();

    public static Trouble Explain(string output) => Find(output)
        ?? new Trouble(TroubleKind.Other, "연결하지 못했습니다.", output.Split('\n').LastOrDefault(l => l.Trim().Length > 0)is { } line ? Bare(line) : "");
}
