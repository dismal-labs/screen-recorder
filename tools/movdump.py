#!/usr/bin/env python3
"""Dump and sanity-check a QuickTime .mov written by ScreenRecorder (no ffmpeg needed).

    python movdump.py file.mov [--check-samples]

Prints the box tree, then per track: handler, codec, timescale, sample count, keyframes,
chunk-offset box (stco/co64) and, for the timecode track, the start timecode and flags.
--check-samples also verifies that every sample lies inside mdat; PNG samples are fully
decoded (zlib + CRC) and H.264/HEVC samples are checked to be valid 4-byte length-prefixed NALs.
Exits with status 1 if a problem is found.
"""
import struct
import sys
import zlib

CONTAINERS = {"moov", "trak", "edts", "mdia", "minf", "dinf", "stbl", "gmhd", "udta", "tref"}
problems = []


def boxes(f, start, end, parent=None, depth=0, out=None):
    out = [] if out is None else out
    pos = start
    while pos + 8 <= end:
        f.seek(pos)
        size, typ = struct.unpack(">I4s", f.read(8))
        typ = typ.decode("latin-1")
        hdr = 8
        if size == 1:
            size = struct.unpack(">Q", f.read(8))[0]
            hdr = 16
        elif size == 0:
            size = end - pos
        if size < hdr or pos + size > end:
            problems.append(f"bad size {size} for {typ!r} at {pos}")
            return out
        node = {"type": typ, "pos": pos, "size": size, "hdr": hdr, "children": [], "data": b""}
        print("  " * depth + f"{typ} @{pos} size {size}" + (" (64-bit)" if hdr == 16 else ""))
        if typ in CONTAINERS or (typ == "tmcd" and parent == "gmhd"):
            boxes(f, pos + hdr, pos + size, typ, depth + 1, node["children"])
        elif typ != "mdat":
            f.seek(pos + hdr)
            node["data"] = f.read(size - hdr)
        out.append(node)
        pos += size
    if pos != end:
        problems.append(f"children of {parent} don't fill it ({pos} != {end})")
    return out


def find(node_list, path):
    cur = node_list
    node = None
    for part in path.split("/"):
        node = next((n for n in cur if n["type"] == part), None)
        if node is None:
            return None
        cur = node["children"]
    return node


def u32(b, o):
    return struct.unpack_from(">I", b, o)[0]


def tc_label(frame, base, df):
    if df:
        drop = base // 30 * 2
        per10 = base * 600 - drop * 9
        per1 = base * 60 - drop
        d, m = divmod(frame, per10)
        frame += drop * 9 * d + (drop * ((m - drop) // per1) if m > drop else 0)
    ff = frame % base
    s = frame // base
    return f"{s // 3600 % 24:02}:{s // 60 % 60:02}:{s % 60:02}{';' if df else ':'}{ff:02}"


def samples(stbl):
    stsz = find(stbl, "stsz")["data"]
    const, count = struct.unpack_from(">II", stsz, 4)
    sizes = [const] * count if const else list(struct.unpack_from(f">{count}I", stsz, 12))
    co = find(stbl, "co64")
    if co:
        n = u32(co["data"], 4)
        offs = list(struct.unpack_from(f">{n}Q", co["data"], 8))
    else:
        d = find(stbl, "stco")["data"]
        n = u32(d, 4)
        offs = list(struct.unpack_from(f">{n}I", d, 8))
    stsc = find(stbl, "stsc")["data"]
    runs = [struct.unpack_from(">III", stsc, 8 + 12 * i)[:2] for i in range(u32(stsc, 4))]
    result, s = [], 0
    for ci, off in enumerate(offs, start=1):
        per = [r for r in runs if r[0] <= ci][-1][1]
        for _ in range(per):
            if s >= len(sizes):
                break
            result.append((off, sizes[s]))
            off += sizes[s]
            s += 1
    if len(result) != len(sizes):
        problems.append(f"stsc/stco cover {len(result)} samples, stsz has {len(sizes)}")
    return result


def check_png(data):
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        return "bad PNG signature"
    pos, idat, w = 8, b"", 0
    while pos < len(data):
        ln, typ = struct.unpack_from(">I4s", data, pos)
        body = data[pos + 8:pos + 8 + ln]
        if zlib.crc32(typ + body) != u32(data, pos + 8 + ln):
            return f"CRC error in {typ}"
        if typ == b"IHDR":
            w, h, bd, ct = struct.unpack_from(">IIBB", body)
        elif typ == b"IDAT":
            idat += body
        pos += 12 + ln
    raw = zlib.decompress(idat)
    bpp = 4 if ct == 6 else 3
    if len(raw) != h * (w * bpp + 1):
        return "wrong decompressed size"
    return None


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    path = sys.argv[1]
    check = "--check-samples" in sys.argv
    with open(path, "rb") as f:
        f.seek(0, 2)
        length = f.tell()
        top = boxes(f, 0, length)
        mdat = find(top, "mdat")
        moov = find(top, "moov")
        if not mdat or not moov:
            print("missing mdat or moov")
            return 1
        mvhd = find(moov["children"], "mvhd")["data"]
        print(f"\nmovie timescale {u32(mvhd, 20 if mvhd[0] else 12)}")
        for trak in [n for n in moov["children"] if n["type"] == "trak"]:
            ch = trak["children"]
            hdlr = find(ch, "mdia/hdlr")["data"][8:12].decode()
            mdhd = find(ch, "mdia/mdhd")["data"]
            ts = u32(mdhd, 20 if mdhd[0] else 12)
            stbl = find(ch, "mdia/minf/stbl")["children"]
            stsd = find(stbl, "stsd")["data"]
            codec = stsd[12:16].decode("latin-1")
            smp = samples(stbl)
            stss = find(stbl, "stss")
            keys = u32(stss["data"], 4) if stss else len(smp)
            stts = find(stbl, "stts")["data"]
            delta = u32(stts, 12) if u32(stts, 4) else 0
            print(f"track {hdlr}: codec {codec!r}, timescale {ts}, {len(smp)} samples, {keys} sync, "
                  f"delta {delta} ({ts / delta if delta else 0:.3f} fps), offsets {'co64' if find(stbl, 'co64') else 'stco'}")
            for off, size in smp:
                if off < mdat["pos"] + mdat["hdr"] or off + size > mdat["pos"] + mdat["size"]:
                    problems.append(f"{hdlr} sample at {off}+{size} is outside mdat")
                    break
            if hdlr == "vide":
                w, h = struct.unpack_from(">HH", stsd, 8 + 32)
                depth = struct.unpack_from(">H", stsd, 8 + 82)[0]
                print(f"  {w}x{h}, depth {depth}")
                tref = find(ch, "tref/tmcd")
                if tref:
                    print(f"  timecode track id {u32(tref['data'], 0)}")
            if hdlr == "tmcd":
                flags, tsc, fd, nf = struct.unpack_from(">IIIB", stsd, 8 + 20)
                f.seek(smp[0][0])
                frame = struct.unpack(">I", f.read(4))[0]
                print(f"  start {tc_label(frame, nf, flags & 1)} (frame {frame}), flags {flags:#x}, "
                      f"{nf} fps base, timescale {tsc}, frame duration {fd}")
            if check and hdlr == "vide":
                for i, (off, size) in enumerate(smp):
                    f.seek(off)
                    data = f.read(size)
                    if codec == "png ":
                        err = check_png(data)
                    else:
                        p, err = 0, None
                        while p < len(data):
                            n = u32(data, p)
                            if n == 0 or p + 4 + n > len(data):
                                err = "bad NAL length"
                                break
                            p += 4 + n
                    if err:
                        problems.append(f"sample {i}: {err}")
                        break
                print("  samples checked")
    for p in problems:
        print("PROBLEM:", p)
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
