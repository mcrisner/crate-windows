import sys, json, itertools
from concurrent.futures import ThreadPoolExecutor
import soundcloud

_sc = None

def client():
    global _sc
    if _sc is None:
        _sc = soundcloud.SoundCloud()
    return _sc

def first(method, q, n):
    return list(itertools.islice(getattr(client(), method)(q, limit=n), n))

def art(o):
    return getattr(o, "artwork_url", None) or getattr(getattr(o, "user", None), "avatar_url", None)

def track(t):
    return {"id": t.id, "title": t.title, "user": t.user.username, "duration": t.duration,
            "permalink_url": t.permalink_url, "artwork_url": art(t), "genre": getattr(t, "genre", None),
            "date": str(getattr(t, "release_date", None) or getattr(t, "created_at", "") or "")}

def pl(p):
    return {"id": p.id, "title": p.title, "user": p.user.username, "track_count": p.track_count,
            "permalink_url": p.permalink_url, "artwork_url": art(p),
            "date": str(getattr(p, "release_date", None) or getattr(p, "created_at", "") or "")}

def full_tracks(items):
    items = list(items)
    missing = [t.id for t in items if not getattr(t, "title", None)]
    got = {}
    for i in range(0, len(missing), 50):
        for t in client().get_tracks(missing[i:i + 50]):
            got[t.id] = t
    return [got.get(t.id, t) for t in items if getattr(got.get(t.id, t), "title", None)]

def handle(cmd, arg=""):
    client()
    if cmd == "warm":
        return {}
    if cmd == "search":
        with ThreadPoolExecutor(4) as ex:
            t = ex.submit(first, "search_tracks", arg, 20)
            a = ex.submit(first, "search_albums", arg, 8)
            p = ex.submit(first, "search_playlists", arg, 6)
            u = ex.submit(first, "search_users", arg, 4)
        sets = []
        for x in a.result() + p.result():
            if x.id not in [y["id"] for y in sets]:
                sets.append(pl(x))
        return {"tracks": [track(x) for x in t.result()], "sets": sets,
                "users": [{"id": x.id, "username": x.username, "permalink_url": x.permalink_url, "track_count": x.track_count,
                           "followers": x.followers_count, "avatar_url": x.avatar_url} for x in u.result()]}
    if cmd == "set":
        return {"tracks": [track(t) for t in full_tracks(client().get_playlist(int(arg)).tracks)]}
    if cmd == "seturl":
        p = client().resolve(arg)
        if p is None or not hasattr(p, "tracks"):
            raise ValueError("SoundCloud didn't recognise this set")
        return {"title": p.title, "total": p.track_count, "tracks": [track(t) for t in full_tracks(p.tracks)]}
    if cmd == "user":
        return {"tracks": [track(t) for t in itertools.islice(client().get_user_tracks(int(arg), limit=50), 100)]}
    raise ValueError(cmd)

if __name__ == "__main__":
    for line in sys.stdin:
        q = json.loads(line)
        try:
            r = {"id": q["id"], "out": handle(*q["args"])}
        except Exception as e:
            r = {"id": q["id"], "error": repr(e)[:200]}
        print("CRATE " + json.dumps(r, default=str), flush=True)
