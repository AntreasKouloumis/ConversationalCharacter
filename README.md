# Conversational Character

A voice-driven virtual human in Unity. Hold the button, ask her something, and she answers out loud with lip sync. It runs on an Android phone.

I built it in October 2026 as a demo for an interview at Cradle, the AI, XR and games lab at Breda University of Applied Sciences, which is why her knowledge base is about Cradle.

## How it works

- Push-to-talk recording from the microphone, transcribed with `gpt-4o-mini-transcribe`.
- `gpt-4o-mini` writes the answer, streamed over server-sent events, with tool calling. The one tool she has fetches live weather from Open-Meteo.
- Questions are matched against a small knowledge base (`knowledge.json`) with `text-embedding-3-small` embeddings, cached on disk. Plain keyword matching is the fallback.
- The reply is cut into sentences while it streams in, and every sentence goes to `gpt-4o-mini-tts` in parallel, so she starts talking before the full answer exists. That brought the time to first audio down from 4.6 s to 2.9 s.
- uLipSync drives the mouth blend shapes of the Unity-chan model from the audio in real time.
- Every stage logs its own latency.

## Code

Everything is in `Assets/ConversationalCharacter`:

- `ConversationalCharacter.cs`: the loop, from microphone to transcription, chat, speech and playback
- `OpenAIService.cs`: transcription, streamed chat with tools, speech and embeddings
- `KnowledgeBase.cs`: retrieval over `knowledge.json`
- `WeatherService.cs`: the weather tool
- `ConversationSubtitles.cs`, `HoldToTalkButton.cs`, `ThinkingPose.cs`: UI and the idle "thinking" pose
- `WavUtility.cs`: microphone clip to WAV

## Run it

1. Open the project in Unity 6000.3.9f1 (URP).
2. In the Package Manager, import the uLipSync sample **00. Common**. It contains the Unity-chan model and is not part of this repo.
3. Set the `OPENAI_API_KEY` environment variable and restart Unity Hub, or fill `apiKeyOverride` on the character for a phone build. Never commit a key.
4. Open `Assets/Scenes/ConversationalCharacterWithLipSync` and press play.

Android builds use IL2CPP and ARM64.

Unity-chan is © Unity Technologies Japan/UCL.
