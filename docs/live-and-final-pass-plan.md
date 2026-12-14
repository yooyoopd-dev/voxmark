# 실시간 자막 반복, 녹음화면 편집, 전역 단축키, 다시 인식 결과 비교 계획

상태: **v1.5.3(#50–#53), v1.5.4(#54·#55) 구현됨.** 작업은 아래 GitHub issue로 관리함. 구현이 끝나면 이 문서와 `CLAUDE.md`를 실제 동작에 맞게 고침.

환경: NVIDIA RTX 4050 사내 PC, `ggml-distil-large-v3.5.bin`, 영어 회의(영어 정확도 우선 모드), v1.5.2.

| 순서 | Issue | 종류 | 내용 | 버전 |
|---|---|---|---|---|
| 1 | #50 | bug | 실시간 자막에서 단어와 문장이 반복됨 | v1.5.3 |
| 2 | #51 | bug | 자막 직접 수정 칸에 테두리가 생김 | v1.5.3 |
| 3 | #52 | enhancement | 녹음화면 이름 수정에서 서브타이틀도 수정 | v1.5.3 |
| 4 | #53 | enhancement | Finishing 화면에서 Settings 열기 | v1.5.3 |
| 5 | #54 | enhancement | 전역 단축키 재정리와 Settings 안내 | v1.5.4 |
| 6 | #55 | enhancement | 다시 인식 결과를 `_final.md`로 쓰고, 실시간 결과와 비교 | v1.5.4 |

## 사용자 결정 사항
- 단축키는 권장안(Ctrl+Alt 방식)을 기본값으로 함. 예전 Alt 방식은 Settings에서 고를 수 있게 남김.
- 다시 인식 결과는 `{base}_final.md`로 따로 씀. `{base}.md`는 실시간 결과로 그대로 둠.
- 이번에는 계획 문서와 issue 등록만 함. 구현은 따로 지시받음.

## 1. 실시간 자막 반복 (#50)

**`transcript.jsonl`에서 확인된 반복**
- 한 줄 안에서 같은 단어가 5번 이상 반복됨: "So, in fact, you know, like, our Korea, Korea, Korea, Korea, Korea, Korea, Korea, Korea, Korea, Korea". "so", "the", "their", "Webinar", "Starry", "please"에서도 같은 일이 생김.
- 짧은 문장이 3번 반복됨: "I'm down in my own", "let's just start off", "it's great", "I don't know".
- 그 밖에 단어나 문장이 2~3번 반복되는 경우가 여러 번 있음.

**지금 필터가 못 거르는 이유** (`SegmentGate`)
- 바로 앞 줄과 **완전히 같은** 줄이 8초 안에 시작할 때만 버림.
- 그래서 아래 네 경우는 모두 통과함.
  - 한 줄 안에서 반복되는 경우. whisper가 한 조각 안에서 같은 단어를 계속 내놓는 디코더 루프임.
  - 한두 단어만 다른 거의 같은 줄.
  - 다른 줄이 끼어든 A-B-A 꼴.
  - 24초 조각 경계를 넘으면서 8초 창 밖으로 벗어난 반복.

**고칠 것**
1. **한 줄 안의 반복 줄이기.** 순수 로직 `RepeatCollapser`를 새로 만들어 `SegmentGate` 안에서 씀. 실시간과 다시 인식 모두에 적용됨.
   - 같은 단어가 연속 4번 이상 나오면 1번으로 줄임.
   - 2~8단어짜리 구절이 연속 3번 이상 나오면 1번으로 줄임.
   - 한 단어가 2~3번 반복되는 것("no, no, no")은 실제 말일 수 있으니 그대로 둠.
   - 줄인 횟수는 자막 띠 상태줄에 표시함.
2. **줄 사이 반복 비교 넓히기.**
   - 바로 앞 1줄 대신 최근 3줄, 30초 창과 비교함.
   - 글자 20자 이상인 줄은 단어 유사도가 90% 이상이면 반복으로 봄.
   - 짧은 맞장구는 지금 규칙(연속 3번째부터 버림)을 유지함.
3. **디코더 쪽 설정 확인.** Whisper.net 1.8.1에 entropy와 logprob 기준값(온도 재시도), 조각당 최대 토큰 수 옵션이 있는지 먼저 확인함. 있는 것만 쓰고, 결과는 이 문서에 기록함.
   - **결과:** `WithEntropyThreshold`, `WithLogProbThreshold`, `WithTemperatureInc`, `WithMaxTokensPerSegment`가 있음. 온도 재시도는 whisper.cpp 기본값(entropy 2.4, logprob −1.0, +0.2)으로 이미 켜져 있어서 그대로 둠. 조각당 최대 토큰 수는 실제 긴 발화를 자를 수 있어서 쓰지 않음.
4. **테스트.** 위 실제 문장으로 Linux 단위 테스트를 만듦. 사람이 실제로 했을 법한 말은 지우지 않는다는 원칙("Tighten these only against recordings")을 지킴.

## 2. 자막 수정 칸 테두리 (#51)
- **원인:** v1.5.2(#47)에서 모든 입력칸에 배경, 테두리, 여백 8,5를 넣었고, 자막 직접 수정 칸도 이걸 물려받음.
- **고칠 것:**
  - `TranscriptView.BeginEdit`의 편집칸만 투명 배경, 테두리 0, 여백 0으로 되돌림. 수정을 시작해도 글자 위치가 그대로임.
  - `TranscriptEditorWindow`의 편집칸도 같은 문제면 같이 고침.
  - Setup과 Settings의 입력칸 테두리는 그대로 둠.

## 3. 서브타이틀 수정 (#52)
- `RecordingWindow.ShowRenameCard`에서 Title 칸 아래에 Subtitle 칸(`Speaker.Role`)을 추가함. 카드 제목은 "Edit speaker"로 바꿈.
- Enter는 저장, Tab은 칸 이동, Esc는 취소.
- 저장하면 아래를 모두 반영함.
  - 타일 서브타이틀 (`SpeakerTile.SetRole`을 새로 만듦)
  - 토스트와 마크 목록
  - `PersistSession`
  - md 앞머리의 `subtitle:`

## 4. Finishing 화면에서 Settings 열기 (#53)
- `ExportWindow`에 "⚙ Settings" 버튼을 추가함. Library와 같은 `SettingsWindow`가 모달로 열림.
- 창을 닫으면 Final pass 영역을 다시 그림. 녹음 후 다시 인식 모드, 모델, 사전을 바꾼 게 바로 반영됨.
- 다시 인식이 도는 동안에는 버튼을 끔. 도중에 모델이 바뀌면 안 되기 때문임.

## 5. 전역 단축키 (#54)
- **지금:**
  - 마크만 전역 키가 있음: Alt+1…0, Alt+Shift+1…6.
  - 마크 닫기(Space)와 되돌리기는 전역 키가 없음.
  - Alt+숫자는 다른 앱이 이미 쓰는 경우가 많음.
  - Alt+Shift는 Windows 입력 언어 전환 키와 겹침.
- **바꾼 뒤 (기본값):**

  | 동작 | 전역 키 |
  |---|---|
  | 화자 1–10 | Ctrl+Alt+1…0 |
  | 화자 11–16 | Ctrl+Alt+Shift+1…6 |

  - v1.5.5(#59)에서 전역 닫기(Ctrl+Alt+Space)와 되돌리기(Ctrl+Alt+Z)는 뺌. 다른 앱과 충돌했음. Space와 Ctrl+Z는 VoxMark 창에 포커스가 있을 때만 동작함.

- **설정 값:** `AppSettingsStore.HotkeyModifier`를 새로 둠. 값은 `ctrl-alt`(기본) 또는 `alt`(예전 방식)이고, 읽고-고치고-쓰기 규칙을 지킴.
- **Settings에 "Global shortcuts" 영역을 새로 만듦:**
  - 키 조합 선택
  - 전역 키 표
  - 마지막 녹음 때 Windows가 거부한 키. `RecordingWindow`가 저장함.
- 녹음화면 머리의 "거부된 키" 알림은 그대로 둠.
- `KeyMap` 표시, 토스트, CLAUDE.md 09 요약을 같이 고침.

## 6. 다시 인식 결과 md와 비교 (#55)
- **지금:** 다시 인식이 끝나면 `RecordingSession.TranscriptPath`가 `transcript.final.jsonl`로 바뀌고 `{base}.md`를 덮어씀. 실시간 결과는 `transcript.jsonl`로만 남음.
- **바꾼 뒤 파일:**

  | 파일 | 내용 |
  |---|---|
  | `{base}.md` | 항상 실시간 결과. `transcript.jsonl`과 실시간 수정 내용으로 만듦 |
  | `{base}_final.md` | 다시 인식 결과. 형식은 같음(10장 계약). `transcription:`에 final pass라고 적음. 분할 녹음이면 `_final_full.md`와 부분별 `_final` 파일도 만듦 |
  | `{base}_compare.md` | 조각별 비교 (아래) |

- **`{base}_compare.md` 형식:**
  - 맨 위에 요약: 바뀐 조각 수/전체, 두 결과의 단어 차이율, 필터로 빠진 줄 수.
  - 다시 인식 조각마다(`{"op":"chunk"}` 줄 기준) `### 시작 → 끝 · S2 · 이름 · N단어 변경` 제목을 둠.
  - 그 아래에 `live:` 줄과 `final:` 줄을 씀. 빠진 단어는 ~~취소선~~, 새로 생긴 단어는 **굵게** 표시함.
- **앱 안 비교 창:**
  - Finishing 화면의 Final pass 영역과 Library의 세션 행에서 엶.
  - 조각마다 실시간 결과와 다시 인식 결과를 좌우로 놓음. 삭제는 빨강 취소선, 추가는 초록.
  - "바뀐 조각만" 필터를 둠.
- **차이 계산:** 순수 로직 `TranscriptDiff`를 새로 만들고 `WerScorer`의 정렬 로직을 함께 씀. Lite에서도 열림.
- **검토 창:** 다시 인식 결과가 있으면 수정을 그쪽 journal에 더함. 그래서 그 수정은 `_final.md`에만 들어감.
- **Library 재내보내기:** 두 세트를 모두 씀.
- **CLAUDE.md:** "Final pass"와 "Output contract"를 고침. 파일만 추가되고 기존 형식은 그대로임.

## 확인 방법
- **Linux 단위 테스트:** `RepeatCollapser`와 넓힌 반복 비교(실제 사례 포함), `TranscriptDiff`, compare md 생성.
- **CI:** 두 exe가 다 나오는지.
- **사용자 PC에서 확인:**
  - distil 영어 회의 10분 녹음에서 반복이 사라졌는지.
  - 자막 수정 칸 모양.
  - 서브타이틀 수정이 md까지 들어가는지.
  - 다른 앱에 포커스가 있을 때 Ctrl+Alt 키가 동작하는지.
  - 다시 인식 후 `_final.md`와 `_compare.md`가 생기는지.
