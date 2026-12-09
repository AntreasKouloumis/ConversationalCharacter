using UnityEngine;
using UnityEngine.EventSystems;

/// <summary>
/// Push-to-talk for touch screens: press and hold to record, release to send.
/// Put it on a UI Button (the Button's colour tint gives the pressed feedback). Leave the Button's OnClick empty.
/// </summary>
public class HoldToTalkButton : MonoBehaviour, IPointerDownHandler, IPointerUpHandler
{
    [SerializeField] private ConversationalCharacter character;

    public void OnPointerDown(PointerEventData eventData)
    {
        if (character != null)
            character.BeginTalk();
    }

    public void OnPointerUp(PointerEventData eventData)
    {
        if (character != null)
            character.EndTalk();
    }
}
