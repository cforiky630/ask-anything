# Local OCR runtime and models

`rapidocrlite.dll` is the unmodified Windows x64 binary from the [RapidOCRLite 5.0.0a16 SDK](https://github.com/RapidAI/RapidOCRLite/releases/tag/v5.0.0a16). SHA-256 of the SDK archive is `4dde8e9e316920a49f0308c4f1c6271309bb1e6fb208ecd0aa48a7b760f2b276`. The SDK licenses are included alongside this notice.

The two ONNX models are PaddleOCR PP-OCRv6 Small weights from [RapidOCR's v3.9.2 model registry](https://github.com/RapidAI/RapidOCR/blob/v3.9.2/python/rapidocr/default_models.yaml). Model copyright belongs to the PaddleOCR authors. [Model license and attribution](https://rapidai.github.io/RapidOCRDocs/main/en/model_licenses/) are provided by RapidOCR. The recognition dictionary is extracted verbatim from the ONNX model's `character` metadata.

| File | SHA-256 |
| --- | --- |
| `PP-OCRv6_det_small.onnx` | `090f04abcd9d9a7498bc4ebf677e4cb9bdce1fe4197ddb7e529f1ef44e1ff94f` |
| `PP-OCRv6_rec_small.onnx` | `6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884` |
