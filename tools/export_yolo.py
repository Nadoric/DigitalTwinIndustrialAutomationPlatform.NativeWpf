"""从本机 Ultralytics 源码导出固定尺寸 CPU ONNX 模型与类别表。"""

import argparse
import os
from pathlib import Path
import shutil
import sys


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-root", type=Path, default=Path(r"D:\YOLO\ultralytics"))
    parser.add_argument("--weights", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--size", type=int, default=640)
    args = parser.parse_args()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    os.environ["YOLO_CONFIG_DIR"] = str(args.output.parent / ".export-config")
    os.environ["YOLO_AUTOINSTALL"] = "false"
    sys.dont_write_bytecode = True
    sys.path.insert(0, str(args.source_root.resolve()))

    from ultralytics import YOLO

    model = YOLO(str(args.weights.resolve()))
    # 网格输出兼容 OpenCV DNN，避免端到端 TopK 对导入器的额外要求。
    exported = Path(model.export(
        format="onnx",
        imgsz=args.size,
        batch=1,
        dynamic=False,
        half=False,
        simplify=False,
        opset=12,
        nms=None,
        device="cpu",
    ))
    shutil.copy2(exported, args.output)
    args.output.with_suffix(".names.txt").write_text(
        "\n".join(model.names[index] for index in range(len(model.names))) + "\n",
        encoding="utf-8",
    )
    print(f"Exported: {args.output.resolve()}")


if __name__ == "__main__":
    main()
