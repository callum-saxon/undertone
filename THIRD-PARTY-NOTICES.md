# Third-party parts

Undertone is built on these open projects and models. Each keeps its own licence.

## Shipped with the app

| Part | What it does | Licence |
|---|---|---|
| [llama.cpp](https://github.com/ggml-org/llama.cpp) (`llama-server` and the ggml libraries, in the `llama` folder) | Runs Undertone's own AI model on this computer | MIT |
| [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) and [ONNX Runtime](https://github.com/microsoft/onnxruntime) | Run the voice model that tells speakers apart | Apache 2.0 (sherpa-onnx), MIT (ONNX Runtime) |
| [Whisper.net](https://github.com/sandrohanea/whisper.net) and [whisper.cpp](https://github.com/ggml-org/whisper.cpp) (Windows) | Turn speech into text | MIT |
| [NAudio](https://github.com/naudio/NAudio) (Windows) | Records the microphone and the call's sound | MIT |
| [PdfPig](https://github.com/UglyToad/PdfPig) (Windows) | Reads PDF files in the context folder | Apache 2.0 |

## Downloaded by the app the first time it needs them

| Model | What it does | Licence |
|---|---|---|
| [Qwen3-4B-Instruct-2507](https://huggingface.co/Qwen/Qwen3-4B-Instruct-2507) and [Qwen3-30B-A3B-Instruct-2507](https://huggingface.co/Qwen/Qwen3-30B-A3B-Instruct-2507), as GGUF files from [Unsloth](https://huggingface.co/unsloth) | Undertone's own AI: answers, explanations, notes | Apache 2.0 |
| [WeSpeaker ResNet34 (VoxCeleb)](https://huggingface.co/Wespeaker/wespeaker-voxceleb-resnet34-LM), as converted for [sherpa-onnx](https://huggingface.co/csukuangfj/speaker-embedding-models) | Voice prints, to tell speakers apart | CC BY 4.0. Wang et al., "Wespeaker: A research and production oriented speaker embedding learning toolkit", ICASSP 2023 |
| [Whisper](https://huggingface.co/ggerganov/whisper.cpp) models (Windows) | Speech to text | MIT |

On a Mac, speech is turned into text by Apple's own speech recognition, which comes with macOS.
