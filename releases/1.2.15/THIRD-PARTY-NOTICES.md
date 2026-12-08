# 第三方资料

QBox 自有代码采用根目录 [LICENSE](LICENSE) 中的 MIT 许可；以下第三方资料保留各自版权与许可声明。

应用名称拼音读音表来自 [mozillazg/pinyin-data](https://github.com/mozillazg/pinyin-data)，固定提交 `fe29ad32bdf352b31a02b9936e537f575432e9a6`，原数据版本 0.16.0，使用 MIT 许可。

Copyright (c) 2016 mozillazg

完整许可保存在 `third_party/pinyin-data/LICENSE`，原始资料和哈希保存在该目录。转换脚本为 `scripts/generate-pinyin-data.py`，生成的无声调读音表编译进核心库；运行时不访问外部服务。

英文 OCR 加速试用包额外包含 [RapidOCR-json v0.2.0](https://github.com/hiroi-sora/RapidOCR-json/tree/v0.2.0)、其上游 [RapidOcrOnnx](https://github.com/RapidAI/RapidOcrOnnx)、OpenCV 4.6.0 与 [ONNX Runtime](https://github.com/microsoft/onnxruntime)。对应许可和第三方声明随试用包放在 `licenses/ocr-fast`。
