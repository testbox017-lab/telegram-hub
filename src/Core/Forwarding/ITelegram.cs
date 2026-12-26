using TL;

namespace Hub.Forwarding;

/// <summary>Запросы к Telegram, которые нужны пересылке. В тестах вместо него — поддельный Telegram.
/// random_id даёт вызывающий: при повторе после обрыва он тот же, поэтому дублей не бывает.</summary>
public interface ITelegram
{
    /// <summary>Подключиться заново (после обрыва). Не удалось — исключение.</summary>
    Task Reconnect();
    Task<MessageBase[]> History(InputPeer peer, int offsetId, DateTime offsetDate, int addOffset, int limit);
    Task<int> Count(InputPeer peer);
    Task<MessageBase[]> ById(InputPeer peer, int[] ids);
    Task<UpdatesBase> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor, int? replyTo);
    Task<UpdatesBase> SendText(InputPeer to, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia);
    Task<UpdatesBase> SendMedia(InputPeer to, InputMedia media, string text, MessageEntity[] entities, long randomId, int? replyTo, bool invertMedia);
    Task<UpdatesBase> SendAlbum(InputPeer to, InputSingleMedia[] items, int? replyTo);
    Task MarkRead(InputPeer peer, int maxId);
    /// <summary>Свежие данные чата; null — не найден.</summary>
    Task<Chat?> Open(InputPeer peer);
    Task<Chat?> Resolve(string username);
    /// <summary>Последнее сообщение в каждом чате: полный id → id сообщения. Не больше 100 чатов.</summary>
    Task<Dictionary<long, int>> TopMessages(InputPeer[] peers);
    Task<ChatList> LoadChats(IRequests via);
    Task<long> SelfId();
    Task<LoadedSubscriptions> LoadSubscriptions(IRequests via);
    /// <summary>Когда пользователь вступил в обычную группу; null — неизвестно.</summary>
    Task<DateTime?> JoinedGroup(long chatId);
    Task<DialogFilterBase?[]> Filters();
    /// <summary>Записывает папку целиком, новую или прежнюю.</summary>
    Task SaveFilter(DialogFilterBase filter);
    Task<bool> Premium();
}
