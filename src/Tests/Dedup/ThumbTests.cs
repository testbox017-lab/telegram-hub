using Hub.Dedup;
using TL;
using static Hub.Tests.Dedup.Make;

namespace Hub.Tests.Dedup;

/// <summary>Картинки окна просмотра, когда Telegram просит подождать.</summary>
public sealed class ThumbTests : EngineTest
{
    private readonly List<(int Id, byte[]? Bytes, Picture Kind)> _shown = [];
    private readonly List<string> _notes = [];

    /// <summary>Фото с крошечным превью внутри сообщения.</summary>
    private static Message WithSmall(int id)
    {
        var m = Msg(id, media: Photo(id));
        var p = (Photo)((MessageMediaPhoto)m.media).photo;
        p.sizes = [new PhotoStrippedSize { type = "i", bytes = [1, 30, 40, (byte)id] }, .. p.sizes];
        return m;
    }

    private Task Load(Engine e, int[] ids, CancellationToken ct = default) =>
        e.Thumbs(Group, ids, (id, b, k) => _shown.Add((id, b, k)), _notes.Add, ct);

    private static RpcException Flood(int seconds) => FakeTelegram.Error("FLOOD_WAIT_X", 420, seconds);

    [Fact]
    public async Task SmallFirstThenFull()
    {
        Put(Group, WithSmall(1), Msg(2, media: Photo(2)));
        Tg.OnThumb = id => id == 1 ? [7] : null;
        await Load(New(), [1, 2, 3]);
        Assert.Equal([(1, Picture.Small), (3, Picture.Gone), (1, Picture.Full), (2, Picture.Full)], _shown.Select(s => (s.Id, s.Kind)));
        Assert.Equal([7], _shown[2].Bytes!);
        Assert.Null(_shown[3].Bytes);
    }

    /// <summary>Пока картинки ждут, пересылка работает: очередь свободна и никого ждать не просит.</summary>
    [Fact]
    public async Task WaitDoesNotHoldQueue()
    {
        Put(Group, WithSmall(1));
        Tg.OnThumb = _ => Tg.Thumbs == 1 ? throw Flood(9) : [7];
        var e = New();
        var free = false;
        OnPause = () =>
        {
            var turn = e.Gate.Enter(None, _ => Assert.Fail("очередь ждёт"));
            free = turn.IsCompletedSuccessfully;
            if (free) turn.Result.Dispose();
        };
        await Load(e, [1]);
        Assert.True(free);
        Assert.Equal((2, Picture.Full), (Tg.Thumbs, _shown[^1].Kind));
        Assert.Contains("через 10 с", _notes[0]);
        Assert.Equal("", _notes[^1]);
    }

    [Fact]
    public async Task GivesUpInsteadOfAskingForever()
    {
        Put(Group, WithSmall(1), Msg(2, media: Photo(2)));
        Tg.OnThumb = _ => throw Flood(5);
        await Load(New(), [1, 2]);
        Assert.Equal(5, Tg.Thumbs);
        Assert.All(_shown, s => Assert.Equal(Picture.Small, s.Kind));   // не окончательно: в следующий раз попросим снова
        Assert.Equal([1, 2], _shown.Select(s => s.Id));
        Assert.Contains("пока не отдаёт", _notes[^1]);
    }

    [Fact]
    public async Task ClosedWindowStopsLoading()
    {
        Put(Group, WithSmall(1), WithSmall(2));
        using var stop = new CancellationTokenSource();
        Tg.OnThumb = _ => throw Flood(5);
        OnPause = stop.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Load(New(), [1, 2], stop.Token));
        Assert.Equal(1, Tg.Thumbs);
    }
}
