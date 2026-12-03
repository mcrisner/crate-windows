import sys, os, json, re

from mutagen import File as MFile
from mutagen.mp4 import MP4, MP4Cover, MP4FreeForm
from mutagen.id3 import (ID3, TIT2, TPE1, TALB, TPE2, TRCK, TPOS, TDRC, TCON, TSRC,
                         COMM, APIC, ID3NoHeaderError)
from mutagen.flac import FLAC, Picture
from mutagen.aiff import AIFF
from mutagen.wave import WAVE
from mutagen.mp3 import MP3

URL_RE = re.compile(r"https?://[^\s<>\"']+")

def s(v):
    if v is None:
        return None
    if isinstance(v, (list, tuple)):
        v = v[0] if v else None
        if v is None:
            return None
    if isinstance(v, bytes):
        v = v.decode("utf-8", "replace")
    if isinstance(v, MP4FreeForm):
        v = bytes(v).decode("utf-8", "replace")
    if hasattr(v, "text"):
        return s(v.text)
    return str(v)

def all_text(tags):
    out = []
    try:
        items = tags.items() if hasattr(tags, "items") else []
    except Exception:
        items = []
    for k, v in items:
        vals = v if isinstance(v, (list, tuple)) else [v]
        for x in vals:
            if isinstance(x, (MP4Cover, Picture)) or isinstance(x, APIC):
                continue
            try:
                if hasattr(x, "url"):
                    out.append(str(x.url))
                if hasattr(x, "text"):
                    t = x.text
                    out.extend(str(i) for i in (t if isinstance(t, list) else [t]))
                elif isinstance(x, MP4FreeForm):
                    out.append(bytes(x).decode("utf-8", "replace"))
                elif isinstance(x, bytes):
                    out.append(x.decode("utf-8", "replace"))
                elif isinstance(x, str):
                    out.append(x)
            except Exception:
                pass
    return out

def codec_of(f):
    info = f.info
    name = type(f).__name__
    if name in ("MP4",):
        c = getattr(info, "codec", "") or ""
        return "alac" if "alac" in c else "aac"
    if name in ("MP3", "EasyMP3"):
        return "mp3"
    if name == "FLAC":
        return "flac"
    if name == "AIFF":
        return "aiff"
    if name == "WAVE":
        return "wav"
    if name == "OggOpus":
        return "opus"
    if name == "OggVorbis":
        return "vorbis"
    return name.lower()

def read(path):
    st = os.stat(path)
    rec = {"path": path, "size": st.st_size, "mtime": st.st_mtime}
    f = MFile(path)
    if f is None:
        rec["error"] = "unsupported"
        return rec
    info = f.info
    rec["duration"] = getattr(info, "length", None)
    rec["bitrate"] = getattr(info, "bitrate", None)
    rec["sample_rate"] = getattr(info, "sample_rate", None)
    rec["bits_per_sample"] = getattr(info, "bits_per_sample", None)
    rec["codec"] = codec_of(f)
    t = f.tags
    title = artist = album = isrc = comment = None
    genre = date = track = disc = album_artist = None
    has_art = False
    if t is not None:
        if isinstance(f, MP4):
            title = s(t.get("\xa9nam")); artist = s(t.get("\xa9ART")); album = s(t.get("\xa9alb"))
            genre = s(t.get("\xa9gen")); date = s(t.get("\xa9day")); album_artist = s(t.get("aART"))
            if t.get("trkn"): track = str(t["trkn"][0][0])
            if t.get("disk"): disc = str(t["disk"][0][0])
            comment = s(t.get("\xa9cmt"))
            for k in t.keys():
                if k.lower().endswith(":isrc"):
                    isrc = s(t[k])
            has_art = bool(t.get("covr"))
        elif isinstance(t, ID3) or hasattr(t, "getall"):
            g = lambda k: s(t.get(k))
            title = g("TIT2"); artist = g("TPE1"); album = g("TALB"); isrc = g("TSRC")
            genre = g("TCON"); date = g("TDRC"); album_artist = g("TPE2")
            track = (g("TRCK") or "").split("/")[0] or None; disc = (g("TPOS") or "").split("/")[0] or None
            comms = t.getall("COMM")
            comment = s(comms[0].text) if comms else None
            has_art = bool(t.getall("APIC"))
        else:
            g = lambda k: s(t.get(k))
            title = g("title"); artist = g("artist"); album = g("album"); isrc = g("isrc")
            genre = g("genre"); date = g("date"); album_artist = g("albumartist")
            track = (g("tracknumber") or "").split("/")[0] or None; disc = (g("discnumber") or "").split("/")[0] or None
            comment = g("comment") or g("description")
            has_art = bool(getattr(f, "pictures", None))
    rec.update(title=title, artist=artist, album=album, isrc=isrc, comment=comment, has_art=has_art,
               genre=genre, date=date, track=track, disc=disc, album_artist=album_artist)
    urls = []
    if t is not None:
        for txt in all_text(t):
            urls.extend(URL_RE.findall(txt))
    rec["urls"] = sorted(set(urls))
    return rec

def cmd_read():
    for line in sys.stdin:
        p = line.rstrip("\n")
        if not p:
            continue
        try:
            rec = read(p)
        except Exception as e:
            rec = {"path": p, "error": repr(e)}
        sys.stdout.write(json.dumps(rec) + "\n")
        sys.stdout.flush()

def numpair(n, total):
    if not n:
        return None
    return f"{n}/{total}" if total else f"{n}"

def write_id3(tags, d, art):
    tags.delall("COMM")
    def put(frame, val):
        key = frame.__name__
        tags.delall(key)
        if val:
            tags.add(frame(encoding=3, text=[val]))
    put(TIT2, d.get("title"))
    put(TPE1, d.get("artist"))
    put(TALB, d.get("album"))
    put(TPE2, d.get("album_artist"))
    put(TRCK, numpair(d.get("track"), d.get("track_total")))
    put(TPOS, numpair(d.get("disc"), d.get("disc_total")))
    put(TDRC, d.get("date") or d.get("year"))
    put(TCON, d.get("genre"))
    put(TSRC, d.get("isrc"))
    if d.get("comment"):
        tags.add(COMM(encoding=3, lang="eng", desc="", text=[d["comment"]]))
    if art:
        tags.delall("APIC")
        tags.add(APIC(encoding=3, mime="image/jpeg", type=3, desc="Cover", data=art))

def write(path, d):
    art = None
    if d.get("artwork_path"):
        with open(d["artwork_path"], "rb") as fh:
            art = fh.read()
    ext = os.path.splitext(path)[1].lower()
    if ext in (".m4a", ".mp4", ".aac", ".alac"):
        f = MP4(path)
        if f.tags is None:
            f.add_tags()
        t = f.tags
        def put(k, v):
            if v:
                t[k] = [v]
            elif k in t:
                del t[k]
        put("\xa9nam", d.get("title")); put("\xa9ART", d.get("artist")); put("\xa9alb", d.get("album"))
        put("aART", d.get("album_artist")); put("\xa9day", d.get("date") or d.get("year"))
        put("\xa9gen", d.get("genre")); put("\xa9cmt", d.get("comment"))
        if d.get("track"):
            t["trkn"] = [(int(d["track"]), int(d.get("track_total") or 0))]
        if d.get("disc"):
            t["disk"] = [(int(d["disc"]), int(d.get("disc_total") or 0))]
        for k in [k for k in t.keys() if k.lower().endswith(":isrc")]:
            del t[k]
        if d.get("isrc"):
            t["----:com.apple.iTunes:ISRC"] = [MP4FreeForm(d["isrc"].encode("utf-8"))]
        if art:
            t["covr"] = [MP4Cover(art, imageformat=MP4Cover.FORMAT_JPEG)]
        f.save()
    elif ext == ".mp3":
        try:
            tags = ID3(path)
        except ID3NoHeaderError:
            tags = ID3()
        write_id3(tags, d, art)
        tags.save(path, v2_version=3)
    elif ext in (".aif", ".aiff"):
        f = AIFF(path)
        if f.tags is None:
            f.add_tags()
        write_id3(f.tags, d, art)
        f.save()
    elif ext == ".wav":
        f = WAVE(path)
        if f.tags is None:
            f.add_tags()
        write_id3(f.tags, d, art)
        f.save()
    elif ext == ".flac":
        f = FLAC(path)
        mapping = {"title": "title", "artist": "artist", "album": "album", "album_artist": "albumartist",
                   "genre": "genre", "isrc": "isrc", "comment": "comment"}
        for src, dst in mapping.items():
            if d.get(src):
                f[dst] = [d[src]]
            elif dst in f:
                del f[dst]
        if d.get("date") or d.get("year"):
            f["date"] = [d.get("date") or d.get("year")]
        if d.get("track"):
            f["tracknumber"] = [str(d["track"])]
            if d.get("track_total"):
                f["tracktotal"] = [str(d["track_total"])]
        if d.get("disc"):
            f["discnumber"] = [str(d["disc"])]
        if art:
            f.clear_pictures()
            p = Picture(); p.type = 3; p.mime = "image/jpeg"; p.data = art
            f.add_picture(p)
        f.save()
    else:
        raise SystemExit(f"unsupported format for tagging: {ext}")

if __name__ == "__main__":
    if sys.argv[1] == "read":
        cmd_read()
    elif sys.argv[1] == "write":
        write(sys.argv[2], json.load(sys.stdin))
        print(json.dumps(read(sys.argv[2])))
