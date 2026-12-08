"""
解析 MP4 文件的编码信息，用于诊断缩略图取帧失败原因。
只读操作，不修改任何文件。
"""
import struct
import sys


def read_boxes(data, start, end):
    """读取指定范围内的所有 box: (type, payload_start, payload_end, box_start)"""
    boxes = []
    pos = start
    while pos + 8 <= end:
        size = struct.unpack('>I', data[pos:pos + 4])[0]
        btype = data[pos + 4:pos + 8].decode('latin-1', errors='replace')
        header = 8
        if size == 1:
            if pos + 16 > end:
                break
            size = struct.unpack('>Q', data[pos + 8:pos + 16])[0]
            header = 16
        elif size == 0:
            size = end - pos
        if size < header or pos + size > end:
            break
        boxes.append((btype, pos + header, pos + size, pos))
        pos += size
    return boxes


def find_box(data, start, end, path):
    """按路径查找 box，path 如 ['moov','trak','mdia']"""
    cur_start, cur_end = start, end
    for name in path:
        found = None
        for btype, ps, pe, bs in read_boxes(data, cur_start, cur_end):
            if btype == name:
                found = (ps, pe)
                break
        if not found:
            return None
        cur_start, cur_end = found
    return (cur_start, cur_end)


def parse_stsd(data, start, end):
    """从 stsd 中提取编码格式（sample entry 类型）"""
    boxes = read_boxes(data, start, end)
    results = []
    for btype, ps, pe, bs in boxes:
        # stsd 的 payload: version(1)+flags(3)+entry_count(4)，随后是 entries
        entries_start = ps + 8
        for etype, eps, epe, ebs in read_boxes(data, entries_start, pe):
            # entry 的前 8 字节是 size+type，其后是 6 字节 reserved + 2 字节 data_ref_index
            # 对于视频 entry，再往后是 16 字节 pre_defined/reserved...
            info = {'format': etype}
            # 视频 sample entry: 6 reserved + 2 data_ref_idx + 16 video info + 2 width + 2 height
            try:
                if eps + 24 <= epe:
                    w, h = struct.unpack('>HH', data[eps + 24:eps + 28])
                    info['width'] = w
                    info['height'] = h
            except Exception:
                pass
            results.append(info)
    return results


def main(path):
    with open(path, 'rb') as f:
        # 只读取需要的部分：文件头 + moov（moov 可能在尾部）
        f.seek(0, 2)
        size = f.tell()
        f.seek(0)
        head = f.read(64 * 1024)
        # moov 通常在尾部，读最后 4MB
        tail_size = min(size, 4 * 1024 * 1024)
        f.seek(size - tail_size)
        tail = f.read(tail_size)

    print(f"文件大小: {size:,} 字节")
    print(f"文件头 (ftyp): {head[4:12]}")
    print()

    # 在 tail 中寻找 moov
    data = tail
    offset_base = size - tail_size
    moov_pos = data.find(b'moov')
    if moov_pos < 0:
        print("未在尾部找到 moov box（可能位于文件头部）")
        data = head
        offset_base = 0
        moov_pos = data.find(b'moov')
        if moov_pos < 0:
            print("未找到 moov box —— 文件可能损坏或未完成写入")
            return

    # moov box 起点（size 字段在 type 前 4 字节）
    box_start = moov_pos - 4
    mov_size = struct.unpack('>I', data[box_start:box_start + 4])[0]
    print(f"moov box: 位置约 {offset_base + box_start:,}, 大小 {mov_size:,}")
    print()

    # 遍历所有 trak，找视频轨和音频轨
    moov_payload_start = box_start + 8
    moov_payload_end = box_start + mov_size
    if moov_payload_end > len(data):
        moov_payload_end = len(data)

    traks = [b for b in read_boxes(data, moov_payload_start, moov_payload_end) if b[0] == 'trak']
    print(f"轨道数: {len(traks)}")
    print()

    for i, (_, tps, tpe, _) in enumerate(traks):
        print(f"--- 轨道 {i + 1} ---")

        # hdlr: 判断轨道类型
        hdlr = find_box(data, tps, tpe, ['mdia', 'hdlr'])
        handler = "unknown"
        if hdlr:
            # hdlr payload: version+flags(4) + pre_defined(4) + handler_type(4)
            handler = data[hdlr[0] + 8:hdlr[0] + 12].decode('latin-1', errors='replace')
        print(f"  类型(handler): {handler}")

        # stsd: 编码格式
        stsd = find_box(data, tps, tpe, ['mdia', 'minf', 'stbl', 'stsd'])
        if stsd:
            entries = parse_stsd(data, stsd[0], stsd[1])
            for e in entries:
                fmt = e['format']
                extra = ""
                if 'width' in e and e.get('width'):
                    extra = f"  {e['width']}x{e['height']}"
                print(f"  编码格式(codec): {fmt}{extra}")

                # 识别常见格式
                known = {
                    'avc1': 'H.264/AVC',
                    'avc3': 'H.264/AVC',
                    'hvc1': 'H.265/HEVC',
                    'hev1': 'H.265/HEVC',
                    'mp4v': 'MPEG-4 Visual',
                    'av01': 'AV1',
                    'vp09': 'VP9',
                    'mp4a': 'AAC 音频',
                    'ac-3': 'AC-3 音频',
                    'ec-3': 'E-AC-3 音频',
                    'twos': 'PCM 音频',
                    'sowt': 'PCM 音频',
                }
                if fmt in known:
                    print(f"     -> {known[fmt]}")
                else:
                    print(f"     -> 未识别的编码格式")
        else:
            print("  未找到 stsd")
        print()


if __name__ == '__main__':
    main(sys.argv[1] if len(sys.argv) > 1 else sys.exit("需要文件路径参数"))
