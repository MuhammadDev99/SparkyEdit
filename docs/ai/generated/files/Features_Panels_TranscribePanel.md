# Features/Panels/TranscribePanel (generated file list)

## Features/Panels/TranscribePanel/
- `CaptionEditorControl.cs` (493) CaptionEditorControl : Border - The caption editor: the lines of one transcript's SRT as rows (start, end, text, speaker) that can be changed, inserted and deleted.
- `SpeechTranscribeClient.cs` (173) TranscribeRequest, TranscribedWord, TranscribedGap, TranscribedSpeaker, TranscribeResponse, SpeechTranscribeClient
- `SpeechTranscriptCache.cs` (90) SpeechTranscriptCache - An audio file is transcribed once per engine: the whole file goes to the model the first time, and every later request (any stretch of it, after any cut, in any project) is sliced out of the saved result.
- `TranscribePanelControl.cs` (1633) TranscribePanelControl : Grid - The Audio Transcription panel (a tab of ToolPanels ): transcribes timeline audio (including simultaneous 2-speaker overlaps via MossFormer2 + Qwen3-ASR + ForcedAligner) into standard TextAsset clips.
- `TranscribeRanges.cs` (83) TranscribeRanges - Plans which stretches of an audio FILE are sent to the model when several clips (usually silence-cut pieces of one recording) are transcribed.
- `TranscriptStore.cs` (1482) TranscriptCue, StoredTranscript, StoredSpan, StoredCue, TranscriptMatch, TranscriptLookup, +1 more - One caption line (a group of words) of one speaker.
- `crisper_worker.py` (97) read_exact, write_response, main
- `transcribe_worker.py` (218) configure_storage_env, read_exact, write_response, main
