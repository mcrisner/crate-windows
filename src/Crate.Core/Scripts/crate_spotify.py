import sys, json
import spotapi

def src(o, key="sources"):
    s = ((o or {}).get(key) or [])
    return max(s, key=lambda x: x.get("width") or 0)["url"] if s else None

def rid(o):
    return o.get("id") or (o.get("uri") or "").split(":")[-1]

def names(o):
    return [a["profile"]["name"] for a in ((o.get("artists") or {}).get("items") or [])]

def date(d):
    d = d or {}
    iso = (d.get("isoString") or "")[:10]
    y = str(d.get("year") or iso[:4] or "") or None
    if not iso and y and d.get("month") and d.get("day"):
        iso = "%s-%02d-%02d" % (y, int(d["month"]), int(d["day"]))
    return y, iso or None

def album(a):
    y, _ = date(a.get("date"))
    return {"id": rid(a), "title": a.get("name"), "subtitle": ", ".join(names(a)) or (a.get("type") or "").capitalize(),
            "year": y, "tracks": (a.get("tracks") or {}).get("totalCount") or 0, "art": src(a.get("coverArt"))}

_song = None

def song():
    global _song
    if _song is None:
        _song = spotapi.Song()
        _song.base.part_hash("searchDesktop")
    return _song

def handle(cmd, arg=""):
    out = {}
    if cmd == "warm":
        song()
        return out
    if cmd == "search":
        v = song().query_songs(arg, limit=20)["data"]["searchV2"]
        out = {"tracks": [], "albums": [], "artists": []}
        for it in (v.get("tracksV2") or {}).get("items") or []:
            t = (it.get("item") or {}).get("data") or {}
            if t.get("__typename") != "Track":
                continue
            al = t.get("albumOfTrack") or {}
            out["tracks"].append({"id": rid(t), "title": t["name"], "artists": names(t), "album": al.get("name"),
                                  "duration": (t.get("duration") or {}).get("totalMilliseconds"), "art": src(al.get("coverArt"))})
        for it in ((v.get("albumsV2") or {}).get("items") or [])[:12]:
            a = it.get("data") or {}
            if a.get("__typename") == "Album" and not a.get("isAlbumPreRelease"):
                out["albums"].append(album(a))
        for it in ((v.get("artists") or {}).get("items") or [])[:6]:
            a = it.get("data") or {}
            if a.get("__typename") == "Artist":
                out["artists"].append({"id": rid(a), "title": a["profile"]["name"],
                                       "art": src((a.get("visuals") or {}).get("avatarImage"))})
    elif cmd == "album":
        pub = spotapi.PublicAlbum(arg)
        info = pub.get_album_info(limit=300)["data"]["albumUnion"]
        total = info["tracksV2"]["totalCount"]
        items = list(info["tracksV2"]["items"])
        while len(items) < total:
            more = pub.get_album_info(limit=300, offset=len(items))["data"]["albumUnion"]["tracksV2"]["items"]
            if not more:
                break
            items += more
        y, iso = date(info.get("date"))
        out = {"tracks": []}
        for it in items:
            t = it.get("track") or {}
            if not t.get("name"):
                continue
            out["tracks"].append({"id": rid(t), "title": t["name"], "artists": names(t), "album": info.get("name"),
                                  "album_artist": ", ".join(names(info)) or None, "track": t.get("trackNumber"),
                                  "track_total": total, "disc": t.get("discNumber"), "year": y, "date": iso,
                                  "duration": (t.get("duration") or {}).get("totalMilliseconds"), "art": src(info.get("coverArt"))})
    elif cmd == "artist":
        h = song().base.part_hash("queryArtistDiscographyAll")
        got, seen, offset, total = [], set(), 0, 0
        for _ in range(20):
            r = song().base.client.post("https://api-partner.spotify.com/pathfinder/v1/query", params={
                "operationName": "queryArtistDiscographyAll",
                "variables": json.dumps({"uri": "spotify:artist:" + arg, "offset": offset, "limit": 50, "order": "DATE_DESC"}),
                "extensions": json.dumps({"persistedQuery": {"version": 1, "sha256Hash": h}})}, authenticate=True)
            if r.fail:
                if got:
                    break
                raise RuntimeError("discography failed")
            d = r.response["data"]["artistUnion"]["discography"]["all"]
            total = d.get("totalCount") or 0
            items = d.get("items") or []
            for g in items:
                for rel in ((g.get("releases") or {}).get("items") or [])[:1]:
                    if rid(rel) not in seen:
                        seen.add(rid(rel))
                        got.append(album(rel))
            offset += len(items)
            if not items or offset >= total:
                break
        out = {"albums": got, "total": total}
    return out

if __name__ == "__main__":
    for line in sys.stdin:
        q = json.loads(line)
        try:
            r = {"id": q["id"], "out": handle(*q["args"])}
        except Exception as e:
            r = {"id": q["id"], "error": repr(e)[:200]}
        print("CRATE " + json.dumps(r, default=str), flush=True)
