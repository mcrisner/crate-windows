import sys
import spotdl.utils.search as _search

_orig = _search.reinit_song

def _reinit(song):
    try:
        return _orig(song)
    finally:
        print("CRATE_RESOLVED", flush=True)

_search.reinit_song = _reinit

from spotdl import console_entry_point
sys.argv[0] = "spotdl"
sys.exit(console_entry_point())
