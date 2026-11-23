# Features/Panels/TranscribePanel (generated file list)

## Features/Panels/TranscribePanel/
- `CaptionEditorControl.cs` (493) CaptionEditorControl : Border - The caption editor: the lines of one transcript's SRT as rows (start, end, text, speaker) that can be changed, inserted and deleted.
- `SpeechTranscribeClient.cs` (132) TranscribeRequest, TranscribedWord, TranscribedSpeaker, TranscribeResponse, SpeechTranscribeClient
- `TranscribePanelControl.cs` (1633) TranscribePanelControl : Grid - The Audio Transcription panel (a tab of LeftPanelHost ): transcribes timeline audio (including simultaneous 2-speaker overlaps via MossFormer2 + Qwen3-ASR + ForcedAligner) into standard TextAsset clips.
- `TranscribeRanges.cs` (83) TranscribeRanges - Plans which stretches of an audio FILE are sent to the model when several clips (usually silence-cut pieces of one recording) are transcribed.
- `TranscriptStore.cs` (1482) TranscriptCue, StoredTranscript, StoredSpan, StoredCue, TranscriptMatch, TranscriptLookup, +1 more - One caption line (a group of words) of one speaker.
- `transcribe_worker.py` (202) configure_storage_env, read_exact, write_response, main
