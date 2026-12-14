# Live Caption AI — .NET 10 WPF 단독 실행

Windows x64, .NET 10 SDK, Edge WebView2 Runtime 필요. Python 및 서버 불필요.

1. `dotnet restore` 후 `dotnet run` (프로젝트 폴더에서 실행). Visual Studio에서 csproj를 열어도 됩니다.
2. https://huggingface.co/ggerganov/whisper.cpp/tree/main 에서 `ggml-large-v3-turbo.bin` 또는 `ggml-small.bin`을 다운로드합니다. Faster Whisper 모델 파일과 호환되지 않습니다.
3. 모델 관리 → 추천 `large-v3-turbo-q5_0` 내려받기(574MB) 또는 기존 GGML 모델 선택 → PC 소리 또는 마이크 선택 → 언어 선택 → 인식 시작. 유튜브 주소를 열고 영상 재생.
   한글 등 비 ASCII 문자가 포함된 모델 경로는 메모리 버퍼로 읽습니다. 이 경우 모델 파일 크기만큼 추가 메모리가 필요합니다. 약 2GB 이상 모델은 폴더와 파일 이름이 모두 영문인 경로를 사용하세요.
4. Whisper.net 1.9.1의 CUDA 13 런타임과 CPU 런타임을 사용합니다. GPU 실행에는 호환 NVIDIA 드라이버와 CUDA Toolkit 13이 필요합니다. `CUDA_PATH`의 `bin/x64` 및 `bin`을 앱 프로세스의 DLL 검색 경로에 추가합니다. 시작 후 하단에 실제 선택된 GPU/CPU와 각 구간 처리 시간·RTF를 표시합니다. RTF가 1보다 크면 실시간보다 느리므로 Turbo 또는 small을 선택하세요. GPU를 사용할 수 없으면 CPU로 실행합니다.
5. OBS 자막 창을 열고 OBS 창 캡처에서 Live Caption OBS를 선택한 뒤 크로마 키(녹색)를 적용합니다. 창을 최소화하지 마세요.
6. SRT/TXT 저장 버튼으로 현재 세션을 저장합니다. SRT 시간은 캡처 세션 기준이며 영상 자체 타임라인과 자동 동기화되지 않습니다.

배포(exe 한 개): 아래 명령을 프로젝트 폴더에서 실행하면 `publish\LiveCaption.exe` 하나가 만들어집니다(약 400MB, .NET 런타임과 Whisper CPU/CUDA 라이브러리 포함, 별도 설치 불필요). 모델과 WebView2 Runtime은 별도 필요합니다. 처음 인식을 시작할 때 Whisper 라이브러리를 `%LOCALAPPDATA%\LiveCaption\native`에 풀어 두므로 첫 시작이 몇 초 걸립니다. MODEL·CONFIGURATION 폴더는 exe 옆에 만들어집니다.

```
dotnet publish LiveCaption.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:EmbedNatives=true -p:DebugType=none -o publish
```

모델 관리: 실행 파일 옆 `MODEL` 폴더에 저장하며, 공식 Hugging Face 배포 파일의 크기와 SHA-256을 검증한 뒤 설치합니다. 다운로드 취소/실패 시 미완성 파일을 제거하고 기존 모델은 보존합니다. 선택은 `CONFIGURATION/model.json`에 저장합니다. 관리 창에서 삭제하는 파일은 이 앱의 MODEL 폴더에 있는 모델뿐입니다. 외부 경로에서 선택한 원본은 삭제하지 않습니다.

검증: `dotnet run --project checks/LiveCaption.Checks.csproj`로 다운로드 취소·파일 보존·설정 복원을 확인합니다. 속도 비교는 `dotnet run --project checks/LiveCaption.Checks.csproj -- benchmark <모델 경로> <16kHz mono WAV> chunks`로 실행하며, 마지막에 `cpu`를 추가하면 CPU로 비교합니다. 모델 정확도(CER/WER)는 별도 평가하지 않았습니다.

제한: 기본 출력/입력 장치 중 하나만 사용. PC 전체 소리를 캡처합니다. 2초 고정 구간에 처리 시간이 더해지므로 즉시 출력은 아니며, 문장이 경계에서 잘릴 수 있습니다. 단순 RMS 무음 제거, 과부하 시 오래된 패킷 유실 가능, 중지 시 남은 구간 미처리. WebView2의 YouTube 전체 페이지를 사용하므로 사이트 정책과 전체화면 동작에 영향을 받습니다. OBS는 영상에 자막을 합성하며 CC 송출은 아닙니다.

한국어 번역: 한국어가 아닌 언어가 인식되면 원문 아래에 한국어 번역을 함께 표시하고 SRT/TXT에도 저장합니다. 원문은 먼저 표시되고 번역은 끝나는 대로 갱신됩니다. 번역 방식은 상단 콤보박스에서 고릅니다.
- DeepL: 상단 `DeepL 키` 버튼으로 API 키를 입력합니다(`:fx`로 끝나면 무료 API). 키는 Windows 사용자 계정 기준으로 암호화해 `CONFIGURATION/deepl.key`에 저장하며, 저장된 키가 없으면 환경 변수 `DEEPL_API_KEY`를 사용합니다. 자막 텍스트가 DeepL 서버로 전송됩니다.
- 오프라인: 처음 선택하면 NLLB-200 distilled 600M ONNX 모델(약 900MB)을 `MODEL/nllb-200-distilled-600M`에 내려받습니다(SHA-256 검증). CPU로 실행하며 짧은 자막 한 줄에 1~3초 걸립니다. 지원 언어는 en, ja, zh, es, fr, de, ru입니다. DeepL보다 번역 품질이 떨어질 수 있습니다.
- 번역 확인: `dotnet run --project checks/LiveCaption.Checks.csproj -- translate <모델 폴더> <언어 코드> <텍스트>`

## 라이선스

프로그램 소스는 [MIT License](LICENSE)입니다. 사용한 구성 요소의 라이선스는 각자 따릅니다.

| 구성 요소 | 라이선스 |
|---|---|
| Whisper.net / whisper.cpp / OpenAI Whisper 모델 | MIT |
| NAudio, Microsoft.ML.OnnxRuntime, Microsoft.ML.Tokenizers, WebView2 | MIT / Microsoft 라이선스 |
| NLLB-200 번역 모델 (오프라인 번역, 내려받아 사용) | **CC-BY-NC 4.0** — 비상업적 용도만 허용 |
| DeepL API | DeepL 이용약관 (사용자 본인 키) |

오프라인 번역 모델은 프로그램에 포함되지 않고 사용자가 내려받으며, 상업적으로 쓰려면 모델 라이선스를 따로 확인해야 합니다.
