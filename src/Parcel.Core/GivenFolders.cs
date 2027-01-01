namespace Parcel.Core;

/// <param name="Folders">Only the topmost: what lies in one of them is not named again.</param>
/// <param name="Disks">Not looked into, as that may start a stopped disk.</param>
/// <param name="Whole">False: it took too long, and there may be more.</param>
public sealed record Given(List<string> Folders, List<string> Disks, bool Whole = true, Trouble? Trouble = null);

/// <summary>
/// Finds the folders on a server that were given to the user: their own, those they may write to, and those not everybody may read.
/// SFTP cannot tell, so the server's own shell and find are asked, once and only when the user wants to know. Nothing is put there.
/// </summary>
public static class GivenFolders
{
    /// <summary>
    /// Reads names and rights, never files, and only a few levels deep. The rights of a disk's topmost folder are in the server's memory,
    /// but what is below may have to be read. So only disks without moving parts and the one with the system are looked into,
    /// and any other is named for the user to choose.
    /// </summary>
    const string Script = """
        me=$(id -u)
        t=; command -v timeout >/dev/null 2>&1 && t="timeout 40"
        if find / -maxdepth 0 -readable >/dev/null 2>&1; then all=1; else all=; fi
        look() {
          from=$1; deep=$2; shift 2
          if [ $all ]; then
            $t find "$from" -xdev $deep "$@" -type d \( -user $me -o -writable -o -readable ! -perm -004 \) ! -perm -1002 -print -prune
          else
            $t find "$from" -xdev $deep "$@" -type d \( -user $me -o -exec test -w {} \; -o ! -perm -004 -exec test -r {} \; \) ! -perm -1002 -print -prune
          fi 2>/dev/null </dev/null
        }
        still() {
          n=$(readlink -f "$1") && n=/sys/class/block/${n##*/}
          [ -e "$n/queue" ] || n=$n/..
          [ "$(cat "$n/queue/rotational" 2>/dev/null)" = 0 ]
        }
        if [ "$in" ]; then look "$in" "-mindepth 1 -maxdepth 2" | sed "s/^/F /"; echo END; exit; fi
        set --
        for d in /proc /sys /dev /run /tmp /usr /etc /boot /snap /nix /var/lib /var/log /var/cache /var/spool /var/tmp /var/crash /var/snap; do set -- "$@" -path $d -prune -o; done
        look / "-maxdepth 3" "$@" | sed "s/^/F /"
        [ -r /proc/mounts ] && while read -r disk at kind rest; do
          case $kind in ext*|xfs|btrfs|zfs|f2fs|jfs|bcachefs|vfat|exfat|ntfs*|fuseblk|fuse.mergerfs|nfs|nfs4|cifs) ;; *) continue;; esac
          case $at in /|/boot|/boot/*|/etc/*|/usr/*|/var/lib/*|/snap/*|/nix/*) continue;; esac
          at=$(printf %b "$at")
          if [ "$(look "$at" "-maxdepth 0")" ]; then echo "F $at"
          elif [ -r "$at" ] && [ -x "$at" ]; then
            if still "$disk"; then look "$at" "-maxdepth 2" | sed "s/^/F /"; else echo "D $at"; fi
          fi
        done </proc/mounts
        echo END

        """;

    /// <param name="inside">One of the <see cref="Given.Disks"/>, to look into that one.</param>
    public static Task<Given> FindAsync(Server server, string inside = "", CancellationToken ct = default) => ServerShell.AskAsync(server, 60 /* a stopped disk takes its time */, async (link, ct) =>
    {
        if (await link.LinesAsync($"in='{inside.Replace("'", "'\\''")}'\n{Script}", ct) is not { } lines)
            return Failed(new Trouble(TroubleKind.Other, "이 서버는 찾는 데 필요한 명령을 허용하지 않습니다. / 단추로 맨 위 폴더에 들어가 보세요. SFTP만 되는 계정은 대개 받은 폴더가 거기에 있습니다."));
        List<string> After(string sign) => [.. lines.Where(l => l.StartsWith(sign)).Select(l => l[2..]).Distinct().Order(StringComparer.CurrentCultureIgnoreCase)];
        return new Given(After("F "), After("D "), lines is [.., "END"]);
    }, Failed, ct);

    static Given Failed(Trouble trouble) => new([], [], true, trouble);
}
