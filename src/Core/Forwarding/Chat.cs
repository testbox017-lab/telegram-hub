using TL;

namespace Hub.Forwarding;

public enum ChatKind { Channel, Supergroup, Group, Bot, User }

/// <summary>Группа, канал или чат с ботом — со свежими правами из Telegram.</summary>
public sealed record Chat(long RawId, ChatKind Kind, string Title, long AccessHash = 0)
{
    /// <summary>Источник запрещает пересылку (защищённый контент).</summary>
    public bool Protected { get; init; }
    /// <summary>Почему сюда нельзя писать; null — можно.</summary>
    public string? NoPost { get; init; }
    public string PostRole { get; init; } = "";
    /// <summary>Обычная группа стала супергруппой: новый чат.</summary>
    public InputPeerChannel? MovedTo { get; init; }

    public long Id => FullId(Kind, RawId);
    public string KindName => Name(Kind);

    public InputPeer Peer => Kind switch
    {
        ChatKind.Channel or ChatKind.Supergroup => new InputPeerChannel(RawId, AccessHash),
        ChatKind.Group => new InputPeerChat(RawId),
        _ => new InputPeerUser(RawId, AccessHash),
    };

    public static string Name(ChatKind k) => k switch
    {
        ChatKind.Channel => "канал", ChatKind.Bot => "бот", ChatKind.User => "личный чат", _ => "группа",
    };

    /// <summary>Полный id, как в Telegram-ботах и версии на Python: -100… у каналов и супергрупп, минус у обычных групп.</summary>
    public static long FullId(ChatKind kind, long raw) => kind switch
    {
        ChatKind.Channel or ChatKind.Supergroup => -1_000_000_000_000 - raw,
        ChatKind.Group => -raw,
        _ => raw,
    };

    public static long FullId(Peer p) => p switch
    {
        PeerChannel c => FullId(ChatKind.Channel, c.channel_id),
        PeerChat c => FullId(ChatKind.Group, c.chat_id),
        _ => p.ID,
    };

    public static long FullId(InputPeer p) => p switch
    {
        InputPeerChannel c => FullId(ChatKind.Channel, c.channel_id),
        InputPeerChat c => FullId(ChatKind.Group, c.chat_id),
        _ => p.ID,
    };

    public static Chat? From(IPeerInfo? info) => info switch
    {
        Channel c => FromChannel(c),
        TL.Chat c => FromGroup(c),
        ChannelForbidden c => new(c.id, c.flags.HasFlag(ChannelForbidden.Flags.broadcast) ? ChatKind.Channel : ChatKind.Supergroup, c.title, c.access_hash)
            { NoPost = "чат закрыт для вас" },
        ChatForbidden c => new(c.id, ChatKind.Group, c.title) { NoPost = "чат закрыт для вас" },
        User u => new(u.id, u.IsBot ? ChatKind.Bot : ChatKind.User, UserName(u), u.access_hash) { PostRole = "личный чат" },
        _ => null,
    };

    public static string UserName(User u)
    {
        var name = $"{u.first_name} {u.last_name}".Trim();
        return name == "" ? $"{u.id}" : name;
    }

    private static Chat FromChannel(Channel c)
    {
        var broadcast = c.flags.HasFlag(Channel.Flags.broadcast);
        var banned = c.banned_rights?.flags ?? 0;
        var defaults = c.default_banned_rights?.flags ?? 0;
        var creator = c.flags.HasFlag(Channel.Flags.creator);
        var admin = c.admin_rights;
        var no = creator ? null
            : c.flags.HasFlag(Channel.Flags.left) ? "вы не состоите в этом чате"
            : (banned & (ChatBannedRights.Flags.view_messages | ChatBannedRights.Flags.send_messages)) != 0 ? "вам запрещено писать в этом чате"
            : broadcast && admin?.flags.HasFlag(ChatAdminRights.Flags.post_messages) != true ? "это канал, а вы не админ с правом публикации"
            : admin == null && defaults.HasFlag(ChatBannedRights.Flags.send_messages) ? "в группе участникам запрещено писать"
            : null;
        return new(c.id, broadcast ? ChatKind.Channel : ChatKind.Supergroup, c.title, c.access_hash)
        {
            Protected = c.flags.HasFlag(Channel.Flags.noforwards), NoPost = no,
            PostRole = creator ? "вы создатель" : broadcast ? "вы админ с правом публикации" : admin != null ? "вы админ" : "вы участник",
        };
    }

    private static Chat FromGroup(TL.Chat c)
    {
        var creator = c.flags.HasFlag(TL.Chat.Flags.creator);
        var no = creator ? null
            : c.flags.HasFlag(TL.Chat.Flags.left) ? "вы не состоите в этом чате"
            : c.admin_rights == null && c.default_banned_rights?.flags.HasFlag(ChatBannedRights.Flags.send_messages) == true
                ? "в группе участникам запрещено писать" : null;
        return new(c.id, ChatKind.Group, c.title)
        {
            Protected = c.flags.HasFlag(TL.Chat.Flags.noforwards), NoPost = no,
            PostRole = creator ? "вы создатель" : c.admin_rights != null ? "вы админ" : "вы участник",
            MovedTo = c.migrated_to is InputChannel m ? new InputPeerChannel(m.channel_id, m.access_hash) : null,
        };
    }
}
