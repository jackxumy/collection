using Collection.Lighting;
using UnityEngine;
using UnityEngine.Rendering;

[ExecuteAlways, DisallowMultipleComponent]
public sealed class ClassroomLighting : MonoBehaviour
{
    [SerializeField] private Light sun;
    [SerializeField] private Light[] pendants;
    [SerializeField] private Renderer[] shades;
    [SerializeField] private LtcAreaLight board;
    [SerializeField] private Renderer boardShade;
    [SerializeField] private Light frontHall;

    static readonly int GiOff = Shader.PropertyToID("_ClassroomGiOff");
    static readonly int Night = Shader.PropertyToID("_ClassroomNight");
    static readonly int Emission = Shader.PropertyToID("_EmissionColor");
    MaterialPropertyBlock properties;
    Color lastGlow;
    Renderer lastShade;
    float initialPendants, initialBoard, initialHall;

    Vector2 initialSize;
    Color initialTint;
    float initialRange;
    public float BoardPointIntensity => board.PointEquivalentIntensity;
    public Vector2 BoardSize => board.Size;
    public Color BoardTint => board.Tint;
    public void SetBoard(Vector2 size, Color tint, float intensity)
    {
        board.ConfigurePointEquivalent(size, tint, intensity, board.Range);
    }

    public float PendantIntensity => pendants[0].intensity;
    public float BoardIntensity => board.Intensity;
    public bool GiEnabled { get; set; } = true;
    public static ClassroomLighting Active { get; private set; }
    [Range(0, 3)] public float BounceStrength = 1f;
    float initialBounce;

    public float FrontHallIntensity => frontHall.intensity;

    void OnEnable()
    {
        Active = this;
        lastShade = null;
        RenderPipelineManager.beginCameraRendering += BeginCamera;
        RenderPipelineManager.endCameraRendering += EndCamera;
    }

    void Start()
    {
        if (!Application.IsPlaying(gameObject)) return;
        initialPendants = PendantIntensity;
        initialBounce = BounceStrength;
        initialBoard = BoardIntensity;
        initialSize = board.Size;
        initialTint = board.Tint;
        initialRange = board.Range;
        initialHall = FrontHallIntensity;
    }

    void BeginCamera(ScriptableRenderContext context, Camera camera)
    {
        if (!sun || (camera.gameObject.scene != gameObject.scene && camera.cameraType != CameraType.SceneView)) return;
        // Match the fixture's visible glow to the one-metre reference, including edits in Scene view.
        if (board && boardShade)
        {
            properties ??= new MaterialPropertyBlock();
            Color glow = board.isActiveAndEnabled
                ? board.Tint.linear * (board.PointEquivalentIntensity * 2.6f) : Color.black;
            if (lastShade != boardShade || lastGlow != glow)
            {
                boardShade.GetPropertyBlock(properties, 0);
                properties.SetVector(Emission, new Vector4(glow.r, glow.g, glow.b, 1f));
                boardShade.SetPropertyBlock(properties, 0);
                lastGlow = glow;
                lastShade = boardShade;
            }
        }
        // Fade the daytime bake through twilight. Below the horizon only a cool night fill remains.
        float elevation = -sun.transform.forward.y;
        float daylight = Mathf.SmoothStep(0, 1, Mathf.InverseLerp(0, 0.26f, elevation));
        Shader.SetGlobalFloat(GiOff, GiEnabled ? 0f : 1f);
        Shader.SetGlobalFloat(Night, 1f - daylight);
    }

    static void EndCamera(ScriptableRenderContext context, Camera camera) => ResetGlobals();

    static void ResetGlobals()
    {
        Shader.SetGlobalFloat(Night, 0f);
        Shader.SetGlobalFloat(GiOff, 0f);
    }

    void OnDisable()
    {
        if (Active == this) Active = null;
        RenderPipelineManager.beginCameraRendering -= BeginCamera;
        RenderPipelineManager.endCameraRendering -= EndCamera;
        ResetGlobals();
    }

    void SetGlow(Renderer shade, float ratio)
    {
        properties ??= new MaterialPropertyBlock();
        shade.GetPropertyBlock(properties);
        properties.SetColor(Emission, shade.sharedMaterial.GetColor(Emission) * ratio);
        shade.SetPropertyBlock(properties);
    }

    public void SetLights(float overhead, float strip, float hall)
    {
        foreach (var lamp in pendants) lamp.intensity = overhead;
        foreach (var shade in shades) SetGlow(shade, overhead / Mathf.Max(.001f, initialPendants));
        board.Configure(board.Size, board.Tint, strip, board.Range);
        frontHall.intensity = hall;
    }

    public void RestoreLights()
    {
        board.Configure(initialSize, initialTint, initialBoard, initialRange);
        GiEnabled = true;
        BounceStrength = initialBounce;
        SetLights(initialPendants, initialBoard, initialHall);
    }
}

