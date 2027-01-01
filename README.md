# Parcel

SFTP 서버의 폴더를 Windows 드라이브(X:, Y:, Z:, W: …)로 씁니다. 서버는 여러 개, 서버마다 드라이브도 여러 개 둘 수 있습니다.

- **어떤 서버든**: SSH(SFTP)로 들어갈 수 있으면 됩니다. 서버에 설치할 것은 없습니다.
- **비밀키로만**: OpenSSH 키를 쓰거나 앱에서 새로 만듭니다. 처음 만난 서버의 지문을 기억하고, 달라지면 연결하지 않습니다.
- **안 쓰면 쉽니다**: 20초 동안 읽고 쓰지 않으면 연결을 닫고, 파일을 열면 저절로 다시 잇습니다. 탐색기가 묻는 목록과 남은 용량은 이 PC의 기억으로 답해서 서버의 하드디스크를 깨우지 않습니다.
- **끊겨도 잃지 않습니다**: 저장한 파일은 먼저 이 PC에 두고 올립니다. 올리는 중에 꺼지면 다음에 켤 때 이어서 올립니다.

## 설치

1. [최신 버전](https://github.com/Demian-git/Parcel/releases/latest)에서 `Parcel.exe`를 받아 실행합니다. 서명되지 않은 앱이라 Windows가 막으면 "추가 정보 → 실행"을 누릅니다.
2. Windows가 관리자 확인을 물으면 "예"를 누릅니다. 폴더를 드라이브로 보여 주는 드라이버 WinFsp를 앱이 받아 설치하는 것이고, 처음 한 번만 나옵니다.
3. **서버 추가**에서 주소, 사용자 이름, 비밀키를 넣고 폴더를 고릅니다.

새 버전은 앱이 알려 주고, **업데이트**를 누르면 바뀝니다. 제거는 Windows 설정 → 앱에서 합니다.

## 알아 둘 것

- 네트워크 드라이브라서 **지운 파일은 휴지통으로 가지 않고 바로 지워집니다.**
- 관리자 권한으로 실행한 프로그램에는 드라이브가 보이지 않습니다. Windows의 네트워크 드라이브가 모두 그렇습니다.
- 다른 기기에서 바꾼 파일은 1분 안에 보입니다. 드라이브 옆의 새로 읽기를 누르면 바로 보입니다.
- 읽은 파일은 드라이브마다 10GB까지 이 PC에 남겨 두어 다시 열 때 서버를 깨우지 않습니다. 넘치거나 이 PC의 여유 공간이 5GB보다 적어지면 오래된 것부터 지웁니다.
- "파일 n개 올리는 중"일 때 PC를 끄면 그 파일은 다음에 켤 때까지 서버에 없습니다.
- 서버의 디스크가 실제로 멈추는 것은 서버의 설정(`hdparm` 등)에 달려 있고, 같은 디스크를 쓰는 다른 프로그램이 있으면 멈추지 않습니다.

## 만들기

.NET 10 SDK만 있으면 Linux에서도 빌드됩니다.

```sh
./fetch.sh                      # rclone을 받아 해시를 확인
dotnet test tests/Parcel.Tests  # 진짜 SFTP 서버와 드라이브로 검사 (Linux는 FUSE, Windows는 WinFsp)
./build.sh                      # dist/Parcel.exe
./release.sh "바뀐 점"           # Directory.Build.props의 버전으로 GitHub에 배포
```

업데이트는 저장소 밖에 있는 키(`~/.config/parcel/update-key.pem`)로 서명한 것만 설치됩니다. 이 키를 잃으면 이미 설치된 앱에 업데이트를 보낼 수 없습니다.

| 폴더 | 내용 |
| --- | --- |
| `src/Parcel.Core` | 서버, 드라이브, 설정, 업데이트. 화면과 Windows를 모릅니다 |
| `src/Parcel.Desktop` | Windows 앱 (Avalonia, Chalk 디자인) |
| `tests/smoke.ps1` | 완성된 exe를 실제 Windows에서 써 보는 검사 (GitHub Actions) |

[rclone](https://rclone.org)이 SFTP와 캐시를, [WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos](https://github.com/winfsp/winfsp)가 드라이브를 맡습니다. [THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES.txt)
