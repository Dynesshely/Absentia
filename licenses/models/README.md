# 模型许可（YuNet / SFace）

随 Absentia 分发的两个 ONNX 模型来自 OpenCV Zoo（`opencv/opencv_zoo`，`main` 分支）。
模型由 `tools/fetch-models.ps1` 下载，并固定 SHA-256；抓取/核对日期：2026-12-17。

| 文件（安装包 `models/`）| 来源 | 许可 | 许可文本 |
| :--- | :--- | :--- | :--- |
| `face_detection_yunet_2023mar.onnx`（232,589 B）| <https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet> | MIT，Copyright (c) 2020 Shiqi Yu | `YuNet-LICENSE.txt` |
| `face_recognition_sface_2021dec.onnx`（38,696,353 B）| <https://github.com/opencv/opencv_zoo/tree/main/models/face_recognition_sface> | Apache-2.0 | `SFace-LICENSE.txt`（另有 `../Apache-2.0.txt`）|

SHA-256（取自 `tools/fetch-models.ps1`）：

- `face_detection_yunet_2023mar.onnx`：`8F2383E4DD3CFBB4553EA8718107FC0423210DC964F9F4280604804ED2552FA4`
- `face_recognition_sface_2021dec.onnx`：`0BA9FBFA01B5270C96627C4EF784DA859931E02F04419C829E83484087C34E79`

许可原文地址：

- <https://github.com/opencv/opencv_zoo/blob/main/models/face_detection_yunet/LICENSE>（`YuNet-LICENSE.txt`，原样复制）
- <https://github.com/opencv/opencv_zoo/blob/main/models/face_recognition_sface/LICENSE>（`SFace-LICENSE.txt`，原样复制，Apache License 2.0 全文）

**未确认**：这两个模型的模型卡没有写明训练数据集的许可；如需主张模型本身的商业授权，需另行复核上游模型卡与论文（见 `../UNCONFIRMED.md`）。
