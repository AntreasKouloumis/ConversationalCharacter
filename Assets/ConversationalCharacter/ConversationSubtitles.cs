using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Decluttered conversation UI:
/// - The talk button doubles as the status: its label and colour show idle, listening, thinking and speaking.
/// - What the user said shows briefly in italics, then fades out.
/// - The reply shows as subtitles, only the sentence currently being spoken.
/// - The latency line is shown as is.
/// Every field is optional; leave one empty to hide that part.
/// </summary>
public class ConversationSubtitles : MonoBehaviour
{
    [SerializeField] private ConversationalCharacter character;

    [Header("Texts")]
    [Tooltip("Optional separate status line. Leave empty when the talk button shows the status.")]
    [SerializeField] private TMP_Text statusText;
    [SerializeField] private TMP_Text userText;
    [SerializeField] private TMP_Text characterText;
    [SerializeField] private TMP_Text latencyText;

    [Header("Talk button as status")]
    [SerializeField] private TMP_Text buttonLabel;
    [Tooltip("The button's background Image.")]
    [SerializeField] private Graphic buttonGraphic;
    [SerializeField] private string idleLabel = "Hold to talk";
    [SerializeField] private Color idleColor = new(0.1f, 0.1f, 0.1f, 0.85f);
    [SerializeField] private Color listeningColor = new(0.85f, 0.2f, 0.2f, 0.9f);
    [SerializeField] private Color thinkingColor = new(0.95f, 0.6f, 0.1f, 0.9f);
    [SerializeField] private Color speakingColor = new(0.2f, 0.65f, 0.35f, 0.9f);
    [SerializeField] private Color noticeColor = new(0.45f, 0.45f, 0.45f, 0.9f);
    [Tooltip("How long a notice (too short, not heard, error) stays on the button.")]
    [SerializeField] private float noticeSeconds = 2.5f;

    [Header("Subtitles")]
    [Tooltip("Show only the sentence being spoken instead of the whole reply so far.")]
    [SerializeField] private bool showCurrentSentenceOnly = true;

    private Coroutine _noticeRoutine;
    private string _lastReply = "";

    private void OnEnable()
    {
        if (!character)
        {
            Debug.LogWarning("[Subtitles] No character assigned.");
            return;
        }

        character.StateChanged += OnStateChanged;
        character.StatusChanged += OnStatusChanged;
        character.UserSaid += OnUserSaid;
        character.CharacterSaid += OnCharacterSaid;
        character.LatencyMeasured += OnLatencyMeasured;

        SetText(userText, "");
        SetText(characterText, "");
        SetText(latencyText, "");
        ApplyIdleLook();
    }

    private void OnDisable()
    {
        if (!character)
            return;

        character.StateChanged -= OnStateChanged;
        character.StatusChanged -= OnStatusChanged;
        character.UserSaid -= OnUserSaid;
        character.CharacterSaid -= OnCharacterSaid;
        character.LatencyMeasured -= OnLatencyMeasured;
    }

    private void OnStateChanged(ConversationState state)
    {
        if (_noticeRoutine != null)
        {
            StopCoroutine(_noticeRoutine);
            _noticeRoutine = null;
        }

        SetButtonColor(state switch
        {
            ConversationState.Listening => listeningColor,
            ConversationState.Thinking => thinkingColor,
            ConversationState.Speaking => speakingColor,
            ConversationState.Notice => noticeColor,
            _ => idleColor
        });

        switch (state)
        {
            case ConversationState.Listening:
                // A new turn starts: clear the previous exchange.
                SetText(userText, "");
                SetText(characterText, "");
                break;
            case ConversationState.Notice:
                _noticeRoutine = StartCoroutine(RevertNoticeAfterDelay());
                break;
        }
    }

    private void OnStatusChanged(string status)
    {
        SetText(statusText, status);
        SetText(buttonLabel, status);
    }

    private void OnUserSaid(string transcript)
    {
        _lastReply = "";
        SetText(characterText, "");

        if (!userText)
            return;

        userText.text = $"<i>\"{transcript}\"</i>";
    }

    private void OnCharacterSaid(string replySoFar)
    {
        string shown = replySoFar;

        // CharacterSaid sends the whole reply so far; keep only the newly added sentence.
        if (showCurrentSentenceOnly && replySoFar.StartsWith(_lastReply) && replySoFar.Length > _lastReply.Length)
            shown = replySoFar.Substring(_lastReply.Length).Trim();

        _lastReply = replySoFar;
        SetText(characterText, shown);
    }

    private void OnLatencyMeasured(string latency) => SetText(latencyText, latency);

    private IEnumerator RevertNoticeAfterDelay()
    {
        yield return new WaitForSeconds(noticeSeconds);
        if (character.State == ConversationState.Notice)
            ApplyIdleLook();
        _noticeRoutine = null;
    }

    private void ApplyIdleLook()
    {
        SetButtonColor(idleColor);
        SetText(buttonLabel, idleLabel);
        SetText(statusText, idleLabel);
    }

    private void SetButtonColor(Color color)
    {
        if (buttonGraphic)
            buttonGraphic.color = color;
    }

    private static void SetText(TMP_Text target, string value)
    {
        if (target)
            target.text = value;
    }
}
