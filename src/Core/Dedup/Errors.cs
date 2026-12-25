using TL;

namespace Hub.Dedup;

public enum Trouble { None, Flood, Network, Telegram }

/// <summary>Работу нужно остановить; текст понятен человеку.</summary>
public sealed class StopException(string message) : Exception(message);

public static class Errors
{
    private static readonly Dictionary<string, string> Known = new()
    {
        ["PEER_ID_INVALID"] = "чат недоступен: его удалили или вас из него удалили",
        ["CHAT_ID_INVALID"] = "группа больше не существует в прежнем виде (возможно, стала супергруппой)",
        ["CHANNEL_INVALID"] = "чат недоступен",
        ["CHANNEL_PRIVATE"] = "чат стал закрытым или вас из него удалили",
        ["CHAT_ADMIN_REQUIRED"] = "нужны права администратора",
        ["MESSAGE_DELETE_FORBIDDEN"] = "нет права удалять чужие сообщения в этом чате",
        ["USER_BANNED_IN_CHANNEL"] = "вам ограничили действия в этом чате",
        ["CHAT_FORWARDS_RESTRICTED"] = "в чате запрещена пересылка, поэтому корзина с ним не работает",
        ["AUTH_KEY_UNREGISTERED"] = "вход в аккаунт сброшен, войдите заново",
        ["AUTH_KEY_DUPLICATED"] = "вход в аккаунт сброшен, войдите заново",
        ["SESSION_REVOKED"] = "вход в аккаунт сброшен, войдите заново",
        ["SESSION_EXPIRED"] = "вход в аккаунт устарел, войдите заново",
        ["USER_DEACTIVATED"] = "аккаунт удалён или заблокирован",
    };

    public static string Text(Exception e) => e is RpcException r ? Known.GetValueOrDefault(r.Message) ?? r.Message : e.Message.TrimEnd('.');

    /// <summary>Дело в правах или аккаунте: ждать и повторять бесполезно.</summary>
    public static bool IsFatal(Exception e) => e is StopException or PythonBusyException or LoginRequiredException or BrokenFileException or SaveException
        || e is RpcException r && Known.ContainsKey(r.Message);

    public static bool NeedsLogin(Exception e) => e is LoginRequiredException
        || e is RpcException { Message: "AUTH_KEY_UNREGISTERED" or "AUTH_KEY_DUPLICATED" or "SESSION_REVOKED" or "SESSION_EXPIRED" };

    /// <summary>Временная ли это ошибка: подождать и повторить тот же запрос.</summary>
    public static Trouble Kind(Exception e) => e switch
    {
        RpcException { Message: "RANDOM_ID_DUPLICATE" or "AUTH_KEY_DUPLICATED" } => Trouble.None,
        RpcException { Code: 420, X: >= 0 } => Trouble.Flood,
        RpcException { Code: -503 or >= 500 } => Trouble.Telegram,
        RpcException { Code: < 0 } => Trouble.Network,
        RpcException => Trouble.None,
        IOException or System.Net.Sockets.SocketException or TimeoutException or ObjectDisposedException
            or WTelegram.WTException or OperationCanceledException => Trouble.Network,
        _ => Trouble.None,
    };
}
