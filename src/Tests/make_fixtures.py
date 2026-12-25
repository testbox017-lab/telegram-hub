"""Ответы версии на Python на выдуманных данных: с ними сверяются тесты версии на C#.

python -B make_fixtures.py ПАПКА_ВЕРСИИ_НА_PYTHON   (нужны telethon и pillow; запускать из пустой папки)
"""
import base64
import io
import json
import os
import random
import shutil
import sys
import tempfile
from datetime import datetime, timedelta, timezone
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, sys.argv[1])
OUT = Path(__file__).resolve().parent / "fixtures"
os.chdir(tempfile.mkdtemp())

from PIL import Image, ImageDraw  # noqa: E402

from tgdedup import match, scan, store  # noqa: E402
from tgdedup.common import F_DATE, F_GID, F_KIND, F_SIZE, F_W  # noqa: E402

rnd = random.Random(20261224)
KINDS = ["video", "round", "gif", "photo", "document", "audio", "voice", "sticker", "link", "text"]

URLS = ["https://www.Example.com/a/b/?utm_source=x&b=2&a=1#top", "example.com", "http://user:pw@example.com:8080/Path/", "https://t.me/name/15?single",
        "https://example.com/?q=привет+мир&z=%D0%B0", "HTTP://EXAMPLE.COM/A?ref=1&si=2", "https://example.com/a?b=c=d&e", "https://пример.рф/стр?к=ю",
        "https://example.com//x//?a=1&a=0", "https://youtu.be/abc?si=XYZ&t=10", "https://example.com/p%20q?x=~a.b-c_d*(e)'!", " https://example.com/a/ "]
TEXTS = ["привет", "", "  Подпись с пробелами \n", "emoji 😀🎉", "a" * 500]


def picture(n):
    im = Image.new("RGB", (rnd.randint(20, 320), rnd.randint(20, 320)), tuple(rnd.randrange(256) for _ in range(3)))
    d = ImageDraw.Draw(im)
    for _ in range(n):
        x, y = rnd.randrange(im.width), rnd.randrange(im.height)
        d.ellipse([x, y, x + rnd.randint(5, 150), y + rnd.randint(5, 150)], fill=tuple(rnd.randrange(256) for _ in range(3)))
    b = io.BytesIO()
    im.save(b, "JPEG", quality=rnd.choice([40, 75, 95]))
    return b.getvalue()


def files(n, first=1):
    """Группа из n сообщений: немного настоящих дублей, случайных совпадений размера, альбомов и старых записей."""
    out, gid, left = {}, 0, 0
    hashes = [rnd.getrandbits(64) for _ in range(12)]
    for i in range(first, first + n):
        kind = rnd.choice(KINDS)
        if left == 0:
            gid = 0
            if rnd.random() < 0.15:
                gid, left = rnd.getrandbits(50) + 1, rnd.randint(2, 4)
        if left:
            left -= 1
            kind = "photo"
        h = rnd.choice(hashes)
        for _ in range(rnd.choice([0, 0, 1, 3, 9])):
            h ^= 1 << rnd.randrange(64)
        text = kind in ("link", "text")
        e = [kind, rnd.randint(1, n // 2), 0 if text else rnd.randint(1, 6) * 1000, 0 if text else rnd.choice([0, 5, 6]), rnd.choice(["", "A.mp4", "a.MP4", "б.pdf"]),
             (datetime(2026, 1, 1, tzinfo=timezone.utc) + timedelta(minutes=i)).isoformat(),
             rnd.choice([0, 320, 640]), rnd.choice([320, 640]), rnd.choice([None, h, h]), rnd.choice(["", "", "", "aaaaaaaaaaaa", "bbbbbbbbbbbb"]), gid]
        if rnd.random() < 0.08:
            del e[F_W:]       # запись старого формата
        elif rnd.random() < 0.08:
            del e[F_GID]      # альбом неизвестен
        out[str(i)] = e
    return out


def case(loose, policy, caps, n):
    f = files(n)
    kinds = set(rnd.sample(KINDS, rnd.randint(3, len(KINDS)))) | {"photo"}
    groups = match.build_groups(f, kinds, loose, 3)
    items = {k: [(m, f[str(m)][F_DATE], f[str(m)][F_SIZE], 0, f[str(m)][F_KIND], "") for m in v] for k, v in groups.items()}
    plan = match.plan_deletions(items, f, policy, caps)
    b = files(n // 2, first=5000)
    cross = match.cross_matches(b, f, kinds, loose, 3)
    orig_of = {int(k): v[0] for k, v in cross.items()}
    ids = [int(i) for i in f]
    pairs = [(rnd.choice(ids), rnd.choice(ids)) for _ in range(200)]
    return {"files": f, "kinds": sorted(kinds), "loose": loose, "keep": policy, "caps": caps,
            "groups": sorted(groups.values()), "plan": sorted([d[0], o[0], why] for d, o, why in plan),
            "fill": sorted(match.photo_ids_to_fill(f, kinds, loose)), "albums": sorted(match.album_ids_for([d[0][0] for d in plan], f)),
            "source": b, "cross": {str(k): v for k, v in cross.items()}, "planCross": sorted([list(x) for x in match.plan_cross(orig_of, b, f, caps)]),
            "pairs": [[x, y, bool(match.same_file(f[str(x)], f[str(y)], 3))] for x, y in pairs]}


def similar(dist):
    base = [rnd.getrandbits(64) for _ in range(25)]
    items = []
    for i in range(1, 401):
        h = rnd.choice(base)
        for _ in range(rnd.randint(0, 5)):
            h ^= 1 << rnd.randrange(64)
        items.append([i, rnd.randint(10, 13), h])
    return {"dist": dist, "items": items, "groups": sorted(match.cluster_similar([tuple(i) for i in items], dist, chain=False))}


def fetch():
    known = sorted(rnd.sample(range(1, 30000), 9000))
    ids = sorted(set(rnd.sample(known, rnd.choice([5, 300, 2500]))) | set(known[1000:1000 + rnd.randint(1, 900)]))
    factor = rnd.choice([1.0, 1.7, 4.0])
    hist, rest = scan.plan_fetch(ids, known, factor)
    return {"ids": ids, "all": known, "factor": factor, "history": hist, "rest": rest}


pictures = [picture(n) for n in (0, 1, 1, 2, 3, 3, 5, 5, 8, 8, 12, 12, 20, 20)]
data = {
    "urls": [[u, match.norm_url(u)] for u in URLS],
    "keys": [[t, match.key_id(t)] for t in TEXTS],
    "captions": [[t, match.caption_hash(SimpleNamespace(message=t))] for t in TEXTS],
    "pictures": [[base64.b64encode(p).decode(), match.thumb_hash(p)] for p in pictures],
    "cases": [case(loose, policy, caps, n) for loose, policy, caps, n in
              [(False, "earliest", True, 400), (True, "earliest", True, 400), (True, "newest", False, 300), (True, "largest", True, 300), (False, "largest", False, 300)]],
    "similar": [similar(d) for d in (0, 3, 5, 7)],
    "fetch": [fetch() for _ in range(8)],
}
OUT.mkdir(exist_ok=True)
(OUT / "python.json").write_text(json.dumps(data, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")

# База, записанная той версией: формат должен читаться без переделки
cache = store.load_scan_cache(-1001) if store.has_scan_cache(-1001) else store.empty_scan_cache()
for k, v in data["cases"][1]["files"].items():
    cache["files"][k] = v
cache.update(last_id=400, messages=600, text_since=0)
store.save_scan_cache(-1001, cache)
store.mark_checked(-1001, [1, 2, 3])
shutil.copy("scan_-1001.db", OUT / "scan_python.db")
print("ok", {k: len(v) for k, v in data.items()})

# Крошечные превью так, как их присылает Telegram: JPEG со стандартным заголовком, сам заголовок отрезан
from telethon.utils import stripped_photo_to_jpg  # noqa: E402

HEADER = stripped_photo_to_jpg(b"\x01\x1e\x28")[:-2]
TABLES = Image.open(io.BytesIO(HEADER + b"\xff\xd9")).quantization


def stripped(im):
    b = io.BytesIO()
    im.save(b, "JPEG", qtables=TABLES, subsampling="4:2:0")
    raw = b.getvalue()
    tail = raw[raw.index(b"\xff\xda"):]
    return bytes([1, im.height, im.width]) + tail[2 + int.from_bytes(tail[2:4], "big"):-2]


def photo():
    """Похоже на снимок: плавные переходы света, пятна и зерно."""
    w, h = rnd.choice([(40, 30), (30, 40), (40, 22), (40, 40)])
    small = Image.new("RGB", (rnd.randint(4, 9), rnd.randint(4, 9)))
    small.putdata([tuple(rnd.randrange(256) for _ in range(3)) for _ in range(small.width * small.height)])
    im = small.resize((w, h), Image.BICUBIC)
    im.putdata([tuple(min(255, max(0, c + rnd.randint(-12, 12))) for c in p) for p in im.getdata()])
    return im


rows = []
for _ in range(80):
    data = stripped(photo())
    rows.append(f"{base64.b64encode(data).decode()} {match.thumb_hash(stripped_photo_to_jpg(data))}")
(OUT / "stripped.txt").write_text("\n".join(rows) + "\n", encoding="ascii")
