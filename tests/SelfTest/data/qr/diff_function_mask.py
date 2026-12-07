# -*- coding: utf-8 -*-
"""把「参考实现的功能图形占位表」与「本实现的功能图形占位表」逐格比对。

用法：
    <venv>/Scripts/python.exe diff_function_mask.py <本实现导出的 mask 文件>

本实现那份由 SelfTest 的 --qr-cases 开关导出（见 Program.DumpFunctionMask）。
参考实现那份在这里现算：**探针/对齐/时序**直接取库自己 build 出来的空白矩阵
（qrcode.base.precomputed_qr_blanks，不是我抄的），
**格式信息/暗模块/版本信息**按 setup_type_info / setup_type_number 的源码槽位补上。
"""

import sys
import qrcode
import qrcode.main as qmain

precomputed_qr_blanks = qmain.precomputed_qr_blanks


def ref_function_mask(version):
    size = version * 4 + 17
    qr = qrcode.QRCode(version=version, error_correction=1, border=0)
    qr.add_data("A")
    qr.make(fit=False)

    blank = precomputed_qr_blanks[version]
    mask = [[blank[r][c] is not None for c in range(size)] for r in range(size)]

    # 格式信息：两处的槽位（照 setup_type_info 的写法）
    for i in range(15):
        if i < 6:
            mask[i][8] = True
        elif i < 8:
            mask[i + 1][8] = True
        else:
            mask[size - 15 + i][8] = True
    for i in range(15):
        if i < 8:
            mask[8][size - i - 1] = True
        elif i < 9:
            mask[8][15 - i - 1 + 1] = True
        else:
            mask[8][15 - i - 1] = True
    mask[size - 8][8] = True                       # 固定暗模块

    # 版本信息（v7+，照 setup_type_number 的写法）
    if version >= 7:
        for i in range(18):
            mask[i // 3][i % 3 + size - 8 - 3] = True
        for i in range(18):
            mask[i % 3 + size - 8 - 3][i // 3] = True

    return mask


def main():
    path = sys.argv[1]
    mine = {}
    cur = None
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.rstrip("\n")
            if line.startswith("V"):
                cur = int(line[1:])
                mine[cur] = []
            elif cur is not None and line:
                mine[cur].append(line)

    bad = 0
    for v in range(1, 41):
        size = v * 4 + 17
        ref = ref_function_mask(v)
        my = mine.get(v)
        if my is None or len(my) != size:
            print(f"v{v}: 本实现的 mask 行数不对（{len(my) if my else 0} vs {size}）")
            bad += 1
            continue

        diffs = []
        for r in range(size):
            for c in range(size):
                rm = ref[r][c]
                mm = my[r][c] == "1"
                if rm != mm:
                    diffs.append((r, c, rm, mm))

        if diffs:
            bad += 1
            data = sum(1 for r in range(size) for c in range(size) if not ref[r][c])
            print(f"v{v}: 共 {len(diffs)} 格不一致（参考的数据模块 {data} 个，本实现 {data + sum(1 for d in diffs if d[2]) - sum(1 for d in diffs if d[3])} 个）")
            for r, c, rm, mm in diffs[:40]:
                print(f"    (row {r:3d}, col {c:3d})  参考={'功能' if rm else '数据'}  本实现={'功能' if mm else '数据'}")
            if len(diffs) > 40:
                print(f"    …还有 {len(diffs) - 40} 格")

    print()
    print("[MASK-DIFF] OK" if bad == 0 else f"[MASK-DIFF] FAILED {bad} 个版本不一致")


if __name__ == "__main__":
    main()
