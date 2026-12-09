using UnityEngine;

/// <summary>
/// Procedural thinking and idle head motion layered on top of the Animator.
/// While the character is thinking, the head blends into a slight look-up and tilt with a slow sway;
/// otherwise a very subtle idle sway keeps her from looking frozen.
/// Rotations are applied around the character's own axes, so it works regardless of the rig's bone orientation.
/// Requires a humanoid Animator (or assign the bones manually).
/// </summary>
[DefaultExecutionOrder(1000)] // run after other LateUpdate scripts such as look-at or IK helpers
public class ThinkingPose : MonoBehaviour
{
    [SerializeField] private ConversationalCharacter character;
    [SerializeField] private Animator animator;

    [Header("Bones (filled from the humanoid Animator if empty)")]
    [SerializeField] private Transform head;
    [SerializeField] private Transform neck;
    [Range(0f, 1f)]
    [SerializeField] private float neckShare = 0.4f;

    [Header("Thinking pose (degrees, character space)")]
    [Tooltip("Negative looks up.")]
    [SerializeField] private float thinkingPitch = -10f;
    [SerializeField] private float thinkingYaw = 12f;
    [SerializeField] private float thinkingRoll = 10f;
    [SerializeField] private float thinkingSwayDegrees = 3f;
    [SerializeField] private float thinkingSwaySpeed = 0.8f;
    [Tooltip("Blend in/out speed, in full blends per second.")]
    [SerializeField] private float blendSpeed = 3f;

    [Header("Idle sway (always on)")]
    [SerializeField] private float idleSwayDegrees = 1.5f;
    [SerializeField] private float idleSwaySpeed = 0.35f;

    private bool thinking;
    private float weight;

    private void Awake()
    {
        if (animator != null && animator.isHuman)
        {
            if (head == null)
                head = animator.GetBoneTransform(HumanBodyBones.Head);
            if (neck == null)
                neck = animator.GetBoneTransform(HumanBodyBones.Neck);
        }

        if (head == null)
            Debug.LogWarning("[ThinkingPose] No head bone found. Assign a humanoid Animator or the head transform.");
    }

    private void OnEnable()
    {
        if (character != null)
            character.ThinkingChanged += OnThinkingChanged;
    }

    private void OnDisable()
    {
        if (character != null)
            character.ThinkingChanged -= OnThinkingChanged;
    }

    private void OnThinkingChanged(bool value) => thinking = value;

    private void LateUpdate()
    {
        if (head == null)
            return;

        weight = Mathf.MoveTowards(weight, thinking ? 1f : 0f, blendSpeed * Time.deltaTime);
        float eased = Mathf.SmoothStep(0f, 1f, weight);
        float time = Time.time;

        // Thinking: a held look-up/tilt plus a slow side-to-side sway.
        float thinkingSway = Mathf.Sin(time * thinkingSwaySpeed * Mathf.PI * 2f) * thinkingSwayDegrees;
        float pitch = thinkingPitch * eased;
        float yaw = (thinkingYaw + thinkingSway) * eased;
        float roll = thinkingRoll * eased;

        // Idle: tiny drift on all axes with offset phases so it doesn't look mechanical.
        float idlePhase = time * idleSwaySpeed * Mathf.PI * 2f;
        pitch += Mathf.Sin(idlePhase * 0.9f) * idleSwayDegrees * 0.5f;
        yaw += Mathf.Sin(idlePhase) * idleSwayDegrees;
        roll += Mathf.Sin(idlePhase * 0.7f + 1.3f) * idleSwayDegrees * 0.6f;

        Transform root = transform;

        if (neck != null)
        {
            ApplyOffset(neck, root, pitch * neckShare, yaw * neckShare, roll * neckShare);
            ApplyOffset(head, root, pitch * (1f - neckShare), yaw * (1f - neckShare), roll * (1f - neckShare));
        }
        else
        {
            ApplyOffset(head, root, pitch, yaw, roll);
        }
    }

    /// <summary>
    /// Adds a rotation on top of the bone's animated pose, around the character's right, up and forward axes.
    /// The humanoid Animator rewrites the bones every frame, so offsets never accumulate.
    /// </summary>
    private static void ApplyOffset(Transform bone, Transform root, float pitch, float yaw, float roll)
    {
        Quaternion offset =
            Quaternion.AngleAxis(roll, root.forward) *
            Quaternion.AngleAxis(yaw, root.up) *
            Quaternion.AngleAxis(pitch, root.right);

        bone.rotation = offset * bone.rotation;
    }
}
