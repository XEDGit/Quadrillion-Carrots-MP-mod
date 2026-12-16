"""Takes back the mandragoras players hold in a host's world (each got a copy of the same one before 1.1.4).
  python fix_mandragoras.py [--dir <Game folder>]            says who holds what
  python fix_mandragoras.py [--dir <Game folder>] --apply    sets everyone's to 0; only while the game is closed
Those placed in stones stay. Copies of both files go to runs/save-rescue-mandragoras/<time> first. Friends' numbers are
in qcmp-players-<run>.json; its revisions are raised so that the copy on each friend's PC gives way when they join."""
import argparse
import json
import shutil
import struct
import sys
import time
import uuid
from pathlib import Path

import qc
import realsaves

REV_JUMP = 1_000_000


def _string(d, i):
    n = shift = 0
    while True:
        b = d[i]
        i += 1
        n |= (b & 127) << shift
        shift += 7
        if b < 128:
            return d[i:i + n].decode(), i + n


def _fields(d, cls, names):
    """Offset of the first field value after the definition of cls (.NET BinaryFormatter), which has exactly these
    members; only for classes whose members are numbers and int arrays."""
    at = []
    k = -1
    head = struct.pack("<i", len(names)) + b"".join(bytes([len(n)]) + n.encode() for n in names)
    while (k := d.find(cls.encode() + head, k + 1)) >= 0:
        at.append(k)
    if len(at) != 1:
        raise SystemExit(f"{cls}: {len(at)} definitions in the save, expected 1; nothing changed")
    return at[0] + len(cls) + len(head)


def held_offset(d):
    i = _fields(d, "QuadrillionCarrots.InventorySave",
                ["Carrots", "CarrotsByField", "Mandragoras", "UltimatePoints", "Keys", "Money"])
    if d[i:i + 12] != bytes([0, 7, 0, 0, 0, 0, 8, 8, 8, 8, 8, 11]):
        raise SystemExit("InventorySave: unexpected member types; nothing changed")
    i += 12 + 4 + 4  # types, library id, Carrots
    if d[i] != 9:
        raise SystemExit("InventorySave: unexpected CarrotsByField; nothing changed")
    return i + 5


def placed(d):
    i = _fields(d, "QuadrillionCarrots.TeleportSave", ["MandragoraCount"])
    i += 2 + 4
    n = [struct.unpack_from("<i", d, i)[0]]
    i += 4
    # The other stones: ClassWithId records (1, object id, id of the definition, value).
    ref = None
    while d[i] == 1:
        r = struct.unpack_from("<i", d, i + 5)[0]
        if ref not in (None, r):
            break
        ref = r
        n.append(struct.unpack_from("<i", d, i + 9)[0])
        i += 13
    return n


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--dir", type=Path, default=realsaves.BASE / "Quadrillion Carrots" / "Game")
    ap.add_argument("--apply", action="store_true")
    a = ap.parse_args()
    world = a.dir / "World.bin"
    d = world.read_bytes()
    off = held_offset(d)
    mine = struct.unpack_from("<i", d, off)[0]
    runs = [p for p in a.dir.glob("qcmp-players-*.json") if uuid.UUID(p.stem[len("qcmp-players-"):]).bytes_le in d]
    if len(runs) != 1 or not 0 <= mine < 100:
        raise SystemExit(f"can't tell which players file belongs to this world ({runs}), or odd count {mine}; nothing changed")
    side = json.loads(runs[0].read_text(encoding="utf-8"))
    stones = placed(d)
    print(f"host holds {mine}; placed in stones: {sum(stones)} {stones}")
    for p in side["players"].values():
        print(f"{p['name']} holds {p['mandragoras']} (rev {p['rev']})")
    if not a.apply:
        return 0
    if qc.game_pids():
        raise SystemExit("the game is running; nothing changed")
    if max([mine] + [p["mandragoras"] for p in side["players"].values()]) > 1 or sum(stones) != 1:
        raise SystemExit("not what was reported (one each at most, one placed): someone found or placed more; nothing changed")
    if sum(stones) < 1:
        raise SystemExit("none is placed: taking all of them back would leave nobody with one; nothing changed")
    bak = qc.RUNS / "save-rescue-mandragoras" / time.strftime("%Y%m%d-%H%M%S")
    bak.mkdir(parents=True)
    for p in (world, runs[0]):
        shutil.copy2(p, bak / p.name)
        if (bak / p.name).read_bytes() != p.read_bytes():
            raise SystemExit("the backup differs; nothing changed")
    new = d[:off] + struct.pack("<i", 0) + d[off + 4:]
    for p in side["players"].values():
        if p["mandragoras"]:
            p["mandragoras"] = 0
            p["rev"] += REV_JUMP
    if qc.game_pids() or world.read_bytes() != d:
        raise SystemExit("the game started or the save changed meanwhile; nothing changed")
    for p, data in ((world, new), (runs[0], json.dumps(side, indent=2, ensure_ascii=False).encode("utf-8"))):
        tmp = p.with_name(p.name + ".tmp-fix")
        tmp.write_bytes(data)
        tmp.replace(p)
    now = world.read_bytes()
    ok = len(now) == len(d) and struct.unpack_from("<i", now, off)[0] == 0 and placed(now) == stones
    print(f"{'DONE' if ok else 'CHECK FAILED'}: nobody holds one, {sum(stones)} placed; backup in {bak}")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
