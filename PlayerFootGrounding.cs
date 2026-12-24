using UnityEngine;

/// <summary>
/// Creates a visual-only pivot at the feet and makes small vertical corrections
/// so the lowest planted foot remains aligned with nearby ground. It never moves
/// the NetworkObject root or CharacterController.
/// </summary>
[DisallowMultipleComponent]
public sealed class PlayerFootGrounding : MonoBehaviour
{
    [Header("Ground Detection")]
    [SerializeField] private LayerMask groundLayers = ~0;
    [SerializeField, Min(0.01f)] private float rayStartHeight = 0.35f;
    [SerializeField, Min(0.05f)] private float rayLengthBelowFoot = 0.75f;
    [Tooltip("Vertical clearance between the foot bone origin and the detected floor. Increase this slightly if other players see the shoe clipping into the ground. Start around 0.075 metres and adjust in small 0.005 metre steps.")]
    [Tooltip("Small visible clearance above the floor. Increase in 0.005 m steps if shoes still clip; decrease if the character appears to float.")]
    [SerializeField, Min(0f)] private float footSoleOffset = 0.09f;

    [Header("Pivot Adjustment")]
    [Tooltip("Only apply grounding when at least one foot is this close to the floor.")]
    [SerializeField, Min(0.05f)] private float maximumGroundContactHeight = 0.55f;
    [SerializeField, Min(0.01f)] private float maximumVerticalAdjustment = 0.3f;
    [SerializeField, Min(0.01f)] private float adjustmentSmoothTime = 0.07f;

    private readonly RaycastHit[] raycastHits = new RaycastHit[12];

    private Transform playerRoot;
    private Transform visualRoot;
    private Transform feetPivot;
    private Transform leftFoot;
    private Transform rightFoot;

    private Vector3 pivotBaseLocalPosition;
    private float verticalOffset;
    private float verticalOffsetVelocity;
    private bool initialized;

    /// <summary>The visual-only pivot created at the feet. Null if grounding could not initialize.</summary>
    public Transform Pivot => feetPivot;

    public void Initialize(Animator targetAnimator)
    {
        if (initialized)
            return;

        if (targetAnimator == null)
        {
            Debug.LogWarning("[PlayerFootGrounding] No Animator was supplied.", this);
            return;
        }

        playerRoot = transform;

        if (targetAnimator.avatar != null &&
            targetAnimator.avatar.isValid &&
            targetAnimator.avatar.isHuman)
        {
            leftFoot = targetAnimator.GetBoneTransform(HumanBodyBones.LeftFoot);
            rightFoot = targetAnimator.GetBoneTransform(HumanBodyBones.RightFoot);
        }

        if (leftFoot == null)
            leftFoot = FindBoneByName(targetAnimator.transform, "LeftFoot");
        if (rightFoot == null)
            rightFoot = FindBoneByName(targetAnimator.transform, "RightFoot");

        if (leftFoot == null || rightFoot == null)
        {
            Debug.LogWarning(
                "[PlayerFootGrounding] LeftFoot/RightFoot bones were not found. " +
                "Foot pivot grounding requires a Humanoid avatar or clearly named foot bones.",
                this
            );
            return;
        }

        // Usually the Animator is on a child model. If it is on the player root,
        // wrap the common skeleton branch instead, never the networked root itself.
        visualRoot = targetAnimator.transform == playerRoot
            ? FindCommonSkeletonBranch(leftFoot, rightFoot)
            : targetAnimator.transform;

        if (visualRoot == null || visualRoot == playerRoot || visualRoot.parent == null)
        {
            Debug.LogWarning(
                "[PlayerFootGrounding] Could not find a separate visual hierarchy to pivot. " +
                "The networked player root was left untouched.",
                this
            );
            return;
        }

        Transform originalParent = visualRoot.parent;
        Vector3 feetCenter = (leftFoot.position + rightFoot.position) * 0.5f;

        feetPivot = new GameObject("FeetGroundPivot").transform;
        feetPivot.SetParent(originalParent, true);
        feetPivot.position = feetCenter;
        feetPivot.rotation = visualRoot.rotation;

        // Reparent while preserving the original world pose.
        visualRoot.SetParent(feetPivot, true);
        pivotBaseLocalPosition = feetPivot.localPosition;

        initialized = true;
    }

    private Transform FindBoneByName(Transform root, string targetName)
    {
        Transform[] children = root.GetComponentsInChildren<Transform>(true);
        foreach (Transform child in children)
        {
            if (child.name.Equals(targetName, System.StringComparison.OrdinalIgnoreCase) ||
                child.name.EndsWith(":" + targetName, System.StringComparison.OrdinalIgnoreCase))
            {
                return child;
            }
        }

        return null;
    }

    private Transform FindCommonSkeletonBranch(Transform firstFoot, Transform secondFoot)
    {
        Transform common = firstFoot;

        while (common != null && !secondFoot.IsChildOf(common))
            common = common.parent;

        if (common == null)
            return null;

        while (common.parent != null && common.parent != playerRoot)
            common = common.parent;

        return common.parent == playerRoot ? common : null;
    }

    private void LateUpdate()
    {
        if (!initialized || feetPivot == null || leftFoot == null || rightFoot == null)
            return;

        bool hasLeftGround = TryGetGroundY(leftFoot.position, out float leftGroundY);
        bool hasRightGround = TryGetGroundY(rightFoot.position, out float rightGroundY);

        if (!hasLeftGround && !hasRightGround)
            return;

        // Use the foot with the smallest clearance. During a walk cycle this
        // normally selects the planted foot and ignores the lifted swing foot.
        float lowestClearance = float.PositiveInfinity;

        if (hasLeftGround)
        {
            float clearance = leftFoot.position.y - (leftGroundY + footSoleOffset);
            lowestClearance = Mathf.Min(lowestClearance, clearance);
        }

        if (hasRightGround)
        {
            float clearance = rightFoot.position.y - (rightGroundY + footSoleOffset);
            lowestClearance = Mathf.Min(lowestClearance, clearance);
        }

        // Keep the pivot unchanged during jumps or when both feet are clearly airborne.
        if (lowestClearance > maximumGroundContactHeight ||
            lowestClearance < -maximumVerticalAdjustment * 1.5f)
        {
            return;
        }

        float targetOffset = Mathf.Clamp(
            verticalOffset - lowestClearance,
            -maximumVerticalAdjustment,
            maximumVerticalAdjustment
        );

        verticalOffset = Mathf.SmoothDamp(
            verticalOffset,
            targetOffset,
            ref verticalOffsetVelocity,
            adjustmentSmoothTime
        );

        Vector3 baseWorldPosition = feetPivot.parent.TransformPoint(pivotBaseLocalPosition);
        feetPivot.position = baseWorldPosition + Vector3.up * verticalOffset;
    }

    private bool TryGetGroundY(Vector3 footPosition, out float groundY)
    {
        Vector3 origin = footPosition + Vector3.up * rayStartHeight;
        float maxDistance = rayStartHeight + rayLengthBelowFoot;
        int hitCount = Physics.RaycastNonAlloc(
            origin,
            Vector3.down,
            raycastHits,
            maxDistance,
            groundLayers,
            QueryTriggerInteraction.Ignore
        );

        float nearestDistance = float.PositiveInfinity;
        groundY = 0f;

        for (int i = 0; i < hitCount; i++)
        {
            Collider hitCollider = raycastHits[i].collider;
            if (hitCollider == null)
                continue;

            Transform hitTransform = hitCollider.transform;
            if (hitTransform == playerRoot || hitTransform.IsChildOf(playerRoot))
                continue;

            if (raycastHits[i].distance < nearestDistance)
            {
                nearestDistance = raycastHits[i].distance;
                groundY = raycastHits[i].point.y;
            }
        }

        return !float.IsPositiveInfinity(nearestDistance);
    }
}
