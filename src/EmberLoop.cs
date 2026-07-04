using System.Collections.Generic;
using UnityEngine;

// EMBER LOOP — top-down 3D twin-stick wave survivor (Vampire Survivors family), built around a
// core that is DISTINCT from the studio's two prior survivors:
//   * NEON SWARM = ranged auto-fire projectiles + pause/draft-card level-ups + FRENZY combo.
//   * STAR EATER = a static-radius body aura that melts on contact; positioning IS the attack.
//   * EMBER LOOP (this) = your MOVEMENT PATH is the weapon. You are a blazing comet dragging a
//     burning WAKE across the arena; any cold husk that touches the wake BURNS (passive DPS).
//     The hero skill is the LASSO: when your wake crosses itself you close a loop, and EVERYTHING
//     you encircled DETONATES at once (ENCIRCLE). So the game is drawn, not aimed — you herd the
//     swarm and rope it into rings. Chaining loops fast lights OVERBURN (fever: x2 + hotter wake).
//   Growth is continuous SPARK-ups (no menu): each spark makes the wake longer / wider / hotter and
//   you a touch faster — a visible, escalating brush.  Warm ember wake vs icy husks = the burn zone
//   reads instantly.
//
// 100% code-generated so it renders reliably in WebGL with engine-code stripping disabled:
//   NO Rigidbody / NO colliders anywhere — everything is pure Transform + distance/geometry tests
//   (coin-cruiser lesson). The wake is a single dynamically-rebuilt ribbon Mesh (GC-light, reused
//   Lists). Glowing things use an unlit Sprites/Default material (URP/Unlit gets stripped in the
//   WebGL build -> Shader.Find null -> black screen). Default scene camera/light are stripped and
//   rebuilt so we never double-light or shoot the wrong camera (AutoShot reads Camera.main).
public class EmberLoop : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__EmberLoop");
        go.AddComponent<EmberLoop>();
        DontDestroyOnLoad(go);
    }

    // ---- arena / tuning ----
    const float ARENA_R   = 40f;
    const float PLAYER_R  = 0.66f;
    const float MOVE_BASE = 9.2f;
    const float SPAWN_RING = 25f;
    const float MAX_DT    = 0.05f;
    const int   MAX_ENEMY = 140;

    // ---- wake / trail tuning ----
    // KEY GEOMETRY: to close a loop you must return across your own wake before it ages off. Trail
    // length ~= moveSpeed * trailLife, so the biggest closable loop has radius ~= length/(2*pi).
    // trailLife is therefore generous (2.5s+) so a satisfying cluster-sized ring (~r3) can close.
    const float NODE_STEP  = 0.34f;   // commit a wake node every this many metres of travel
    const int   MAX_NODES  = 170;
    const float MIN_LOOP_AREA = 5.0f; // ignore micro self-intersections (jitter)

    enum State { Playing, Over }
    State state = State.Playing;

    // ---------------------------------------------------------------- entities
    class Husk
    {
        public Transform tr; public int type; public float hp, maxhp, r, speed, dmg, val;
        public float flash, spin, bob; public Vector3 baseScale; public Material mat; public Color baseCol;
        public float burnGlow;
    }
    class Nova { public Transform ring; public float r, maxR, life, maxLife; }

    readonly List<Husk> husks = new List<Husk>();
    readonly List<Nova> novas = new List<Nova>();

    // wake nodes (arena-plane positions, oldest -> newest) + their spawn times
    readonly List<Vector2> nodes = new List<Vector2>();
    readonly List<float>   nodeT = new List<float>();
    // reusable mesh buffers (GC-light)
    readonly List<Vector3> vBuf = new List<Vector3>(MAX_NODES * 2 + 4);
    readonly List<Color>   cBuf = new List<Color>(MAX_NODES * 2 + 4);
    readonly List<int>     tBuf = new List<int>(MAX_NODES * 6 + 12);
    Mesh wakeMesh; Material wakeMat;
    // working polyline reused each frame for burn + intersection (nodes + live head)
    readonly List<Vector2> path = new List<Vector2>(MAX_NODES + 2);

    // ---------------------------------------------------------------- scene refs
    Transform player, cometVisual;
    Light cometLight;
    Transform cam; Camera camComp;
    TextMesh hudScore, hudStat, comboText, banner, dbg, hint;
    Transform spBack, spFill, hpBack, hpFill, flashQuad, tintQuad;
    Material huskMat0, huskMat1, huskMat2, cometCoreMat, cometShellMat;

    // ---------------------------------------------------------------- run state
    float runTime;
    int score, best, kills, spark;             // spark = level
    float hp = 100f, maxHP = 100f;

    // wake growth (driven by spark level)
    float trailLife = 2.5f, trailWidth = 0.95f, burnDps = 30f, moveSpeed = MOVE_BASE;

    // xp toward next spark
    float xp, xpNeed = 8f;

    // loop / overburn
    int loopChain; float loopChainTimer; bool overburn; float overburnTimer; float scoreMult = 1f;
    int totalLoops;

    // spawn director
    float spawnTimer, spawnInterval = 1.0f;

    // input
    bool ptrDown, ptrWasDown; Vector2 ptrStart, ptrCur; Vector3 lastMoveDir = Vector3.forward;
    bool attract = true; float attractTimer; Vector3 attractDir = Vector3.forward;
    float attractAng, attractR = 2.9f; Vector3 attractCen;

    Vector3 camVel;
    float halfH = 6f, halfW = 9f, hudScale = 1f;
    float spY, spW, spH, hpY, hpW, hpH;
    const float HUD_Z = 7f, FOV = 46f;
    bool showDbg; float fps; float damageFlash; float igniteFlash;

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (mr.gameObject.name == "Cube" || mr.gameObject.name == "Sphere") Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("emberloop_best", 0);

        BuildEnvironment();
        BuildArena();
        BuildMaterials();
        BuildPlayer();
        BuildWake();
        BuildCamera();
        BuildHud();
        ResetRun();
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic = 0f, float smooth = 0.4f, bool emissive = false, float emi = 0.7f)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emissive && m.HasProperty("_EmissionColor")) { m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", c * emi); }
        return m;
    }

    // Unlit full-bright material — renders its color regardless of scene lighting. Sprites/Default is
    // GUARANTEED present in the WebGL build (URP/Unlit gets stripped). Cull Off so ribbons show both faces.
    static Material MatUnlit(Color c)
    {
        var sh = Shader.Find("Sprites/Default");
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Lit");
        var m = new Material(sh) { color = c };
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        return m;
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    void BuildMaterials()
    {
        // cold husks: icy blues / violets (contrast the warm ember wake)
        huskMat0 = Mat(new Color(0.42f, 0.68f, 1f),  0.1f, 0.55f, true, 0.55f);  // drifter (ice blue)
        huskMat1 = Mat(new Color(0.72f, 0.5f, 1f),   0.1f, 0.6f,  true, 0.6f);   // darter  (violet)
        huskMat2 = Mat(new Color(0.32f, 0.42f, 0.85f),0.2f, 0.45f, true, 0.5f);  // brute   (deep frost)
    }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        var sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(0.55f, 0.62f, 0.85f);
        sun.intensity = 0.55f;
        sun.transform.rotation = Quaternion.Euler(58f, 24f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.10f, 0.13f, 0.24f);
        RenderSettings.ambientEquatorColor = new Color(0.06f, 0.07f, 0.14f);
        RenderSettings.ambientGroundColor  = new Color(0.02f, 0.02f, 0.05f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.02f, 0.02f, 0.05f);
        RenderSettings.fogStartDistance = 28f;
        RenderSettings.fogEndDistance = 66f;
    }

    void BuildArena()
    {
        var grid = MakeGridTex();
        var floor = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(floor); floor.name = "Floor";
        floor.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        floor.transform.localScale = Vector3.one * (ARENA_R * 2.3f);
        var fm = Mat(new Color(0.05f, 0.06f, 0.11f), 0f, 0.15f, true, 0.9f);
        if (fm.HasProperty("_BaseMap")) fm.SetTexture("_BaseMap", grid);
        if (fm.HasProperty("_MainTex")) fm.SetTexture("_MainTex", grid);
        fm.mainTextureScale = new Vector2(ARENA_R * 0.5f, ARENA_R * 0.5f);
        if (fm.HasProperty("_EmissionMap")) fm.SetTexture("_EmissionMap", grid);
        if (fm.HasProperty("_EmissionColor")) fm.SetColor("_EmissionColor", new Color(0.16f, 0.19f, 0.38f));
        floor.GetComponent<Renderer>().sharedMaterial = fm;

        var ring = new GameObject("Boundary");
        ring.AddComponent<MeshFilter>().sharedMesh = RingMesh(ARENA_R - 0.6f, ARENA_R + 0.9f, 96);
        ring.AddComponent<MeshRenderer>().sharedMaterial = MatUnlit(new Color(1f, 0.5f, 0.2f));
        ring.transform.position = new Vector3(0f, 0.04f, 0f);
        var ring2 = new GameObject("Boundary2");
        ring2.AddComponent<MeshFilter>().sharedMesh = RingMesh(ARENA_R - 3f, ARENA_R - 2.7f, 96);
        ring2.AddComponent<MeshRenderer>().sharedMaterial = MatUnlit(new Color(0.45f, 0.32f, 0.65f));
        ring2.transform.position = new Vector3(0f, 0.03f, 0f);
    }

    static Texture2D MakeGridTex()
    {
        int S = 128; var t = new Texture2D(S, S);
        var bg = new Color(0.045f, 0.05f, 0.10f);
        var line = new Color(0.15f, 0.17f, 0.32f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                bool g = (x == 0 || y == 0 || x == 1 || y == 1);
                t.SetPixel(x, y, g ? line : bg);
            }
        t.Apply(); t.wrapMode = TextureWrapMode.Repeat; t.filterMode = FilterMode.Bilinear;
        return t;
    }

    static Mesh RingMesh(float inner, float outer, int seg)
    {
        var v = new Vector3[seg * 2]; var tri = new int[seg * 6];
        for (int i = 0; i < seg; i++)
        {
            float a = i * Mathf.PI * 2f / seg, c = Mathf.Cos(a), s = Mathf.Sin(a);
            v[i * 2]     = new Vector3(c * outer, 0f, s * outer);
            v[i * 2 + 1] = new Vector3(c * inner, 0f, s * inner);
        }
        for (int i = 0; i < seg; i++)
        {
            int a = i * 2, b = ((i + 1) % seg) * 2, t = i * 6;
            tri[t] = a; tri[t + 1] = a + 1; tri[t + 2] = b;
            tri[t + 3] = b; tri[t + 4] = a + 1; tri[t + 5] = b + 1;
        }
        var m = new Mesh(); m.vertices = v; m.triangles = tri; m.RecalculateNormals(); m.RecalculateBounds();
        return m;
    }

    // ===================================================================== player comet
    void BuildPlayer()
    {
        player = new GameObject("Player").transform;
        cometVisual = new GameObject("CometVisual").transform;
        cometVisual.SetParent(player, false);

        var shell = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        NoCollide(shell); shell.transform.SetParent(cometVisual, false);
        shell.transform.localScale = Vector3.one * 1.35f;
        cometShellMat = MatUnlit(new Color(1f, 0.5f, 0.14f));
        shell.GetComponent<Renderer>().sharedMaterial = cometShellMat;
        shell.name = "Shell";

        var core = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        NoCollide(core); core.transform.SetParent(cometVisual, false);
        core.transform.localScale = Vector3.one * 0.95f;
        core.transform.localPosition = new Vector3(0f, 0.28f, 0f);
        cometCoreMat = MatUnlit(new Color(1f, 0.95f, 0.8f));
        core.GetComponent<Renderer>().sharedMaterial = cometCoreMat;

        player.position = new Vector3(0f, 0.66f, 0f);

        var lgo = new GameObject("CometLight");
        lgo.transform.SetParent(player, false);
        cometLight = lgo.AddComponent<Light>();
        cometLight.type = LightType.Point;
        cometLight.color = new Color(1f, 0.66f, 0.3f);
        cometLight.intensity = 3.0f;
        cometLight.range = 15f;
        cometLight.shadows = LightShadows.None;
    }

    void BuildWake()
    {
        var go = new GameObject("Wake");
        wakeMesh = new Mesh { name = "WakeMesh" };
        wakeMesh.MarkDynamic();
        go.AddComponent<MeshFilter>().sharedMesh = wakeMesh;
        wakeMat = MatUnlit(Color.white);
        go.AddComponent<MeshRenderer>().sharedMaterial = wakeMat;
        go.transform.position = Vector3.zero;
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.015f, 0.02f, 0.045f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 120f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(0f, 20f, -12f);
        cam.rotation = Quaternion.Euler(58f, 0f, 0f);
    }

    // ===================================================================== HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor, TextAlignment align = TextAlignment.Center)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor; t.alignment = align;
        t.transform.SetParent(cam, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    Transform MakeBar(Color c, float emi)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(q);
        q.GetComponent<Renderer>().sharedMaterial = Mat(c, 0f, 0.5f, true, emi);
        q.transform.SetParent(cam, false);
        q.transform.localRotation = Quaternion.identity;
        return q.transform;
    }

    void BuildHud()
    {
        hudScore = MakeText(0.085f, Color.white, TextAnchor.UpperLeft, TextAlignment.Left);
        hudStat  = MakeText(0.060f, new Color(1f, 0.85f, 0.7f), TextAnchor.UpperRight, TextAlignment.Right);
        comboText = MakeText(0.14f, new Color(1f, 0.7f, 0.3f), TextAnchor.MiddleCenter);
        banner   = MakeText(0.13f, Color.white, TextAnchor.MiddleCenter);
        hint     = MakeText(0.055f, new Color(1f, 0.9f, 0.8f), TextAnchor.MiddleCenter);
        dbg      = MakeText(0.040f, new Color(1f, 0.85f, 0.6f), TextAnchor.LowerLeft, TextAlignment.Left);
        dbg.gameObject.SetActive(false);

        spBack = MakeBar(new Color(0.12f, 0.07f, 0.02f), 0.2f);   // spark/xp back
        spFill = MakeBar(new Color(1f, 0.62f, 0.16f), 0.9f);      // spark/xp fill (orange)
        hpBack = MakeBar(new Color(0.2f, 0.04f, 0.06f), 0.2f);
        hpFill = MakeBar(new Color(1f, 0.32f, 0.32f), 0.7f);

        var fsh = Shader.Find("Sprites/Default"); if (fsh == null) fsh = Shader.Find("Universal Render Pipeline/Lit");
        var f = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(f);
        f.GetComponent<Renderer>().sharedMaterial = new Material(fsh) { color = new Color(1f, 0.15f, 0.12f, 0f) };
        f.transform.SetParent(cam, false);
        f.transform.localPosition = new Vector3(0f, 0f, HUD_Z + 1.5f);
        f.transform.localScale = new Vector3(90f, 60f, 1f);
        flashQuad = f.transform; SetAlpha(flashQuad, 0f);

        var tq = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(tq);
        tq.GetComponent<Renderer>().sharedMaterial = new Material(fsh) { color = new Color(1f, 0.5f, 0.15f, 0f) };
        tq.transform.SetParent(cam, false);
        tq.transform.localPosition = new Vector3(0f, 0f, HUD_Z + 1.4f);
        tq.transform.localScale = new Vector3(90f, 60f, 1f);
        tintQuad = tq.transform; SetAlpha(tintQuad, 0f);

        comboText.text = ""; banner.text = "";
        AdjustHud();
    }

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        const float REF = 7.0f;
        hudScale = Mathf.Clamp(halfW / REF, 0.34f, 1.25f);
        float ix = halfW * 0.95f;
        bool portrait = aspect < 0.95f;

        spW = halfW * 1.9f;  spH = halfH * 0.032f; spY = halfH * 0.955f;
        hpW = halfW * 1.5f;  hpH = halfH * 0.038f; hpY = -halfH * 0.955f;
        PlaceBar(spBack, 0f, spY, spW, spH);
        PlaceBar(hpBack, 0f, hpY, hpW, hpH);

        float topY = halfH * 0.80f;
        hudScore.transform.localPosition = new Vector3(-ix, topY, HUD_Z); hudScore.characterSize = 0.078f * hudScale;
        hudStat.transform.localPosition  = new Vector3( ix, topY, HUD_Z); hudStat.characterSize  = 0.054f * hudScale;
        dbg.transform.localPosition      = new Vector3(-ix, -halfH * 0.42f, HUD_Z); dbg.characterSize = 0.040f * hudScale;
        comboText.transform.localPosition = new Vector3(0f, halfH * 0.33f, HUD_Z);
        float bannerY = (state == State.Over) ? -halfH * 0.05f : halfH * 0.12f;
        banner.transform.localPosition    = new Vector3(0f, bannerY, HUD_Z); banner.characterSize = (portrait ? 0.086f : 0.10f) * hudScale;
        hint.transform.localPosition       = new Vector3(0f, -halfH * 0.6f, HUD_Z); hint.characterSize = 0.05f * hudScale;
    }

    void PlaceBar(Transform b, float cx, float cy, float w, float h)
    {
        b.localPosition = new Vector3(cx, cy, HUD_Z);
        b.localScale = new Vector3(w, h, 1f);
    }

    void RefreshBars()
    {
        float sFrac = Mathf.Clamp01(xp / xpNeed);
        float hFrac = Mathf.Clamp01(hp / maxHP);
        spFill.localScale = new Vector3(spW * sFrac, spH * 0.82f, 1f);
        spFill.localPosition = new Vector3(-spW * 0.5f + spW * sFrac * 0.5f, spY, HUD_Z - 0.02f);
        hpFill.localScale = new Vector3(hpW * hFrac, hpH * 0.85f, 1f);
        hpFill.localPosition = new Vector3(-hpW * 0.5f + hpW * hFrac * 0.5f, hpY, HUD_Z - 0.02f);
        var sm = spFill.GetComponent<Renderer>().sharedMaterial;
        Color sc = overburn ? new Color(1f, 0.85f, 0.4f) : new Color(1f, 0.62f, 0.16f);
        if (sm.HasProperty("_EmissionColor")) sm.SetColor("_EmissionColor", sc * (0.9f + sFrac));
        SetBase(sm, sc);
    }

    static void SetBase(Material m, Color c)
    {
        if (m == null) return;
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
    }

    void SetAlpha(Transform t, float a)
    {
        var r = t.GetComponent<Renderer>();
        if (r == null) return;
        var c = r.sharedMaterial.color; c.a = a; r.sharedMaterial.color = c;
    }

    // ===================================================================== run reset
    void ResetRun()
    {
        foreach (var e in husks) if (e.tr) Destroy(e.tr.gameObject); husks.Clear();
        foreach (var n in novas) if (n.ring) Destroy(n.ring.gameObject); novas.Clear();
        nodes.Clear(); nodeT.Clear();

        state = State.Playing;
        runTime = 0f; score = 0; kills = 0; spark = 1;
        maxHP = 100f; hp = 100f;
        trailLife = 2.5f; trailWidth = 0.95f; burnDps = 30f; moveSpeed = MOVE_BASE;
        xp = 0f; xpNeed = 8f;
        loopChain = 0; loopChainTimer = 0f; overburn = false; overburnTimer = 0f; scoreMult = 1f; totalLoops = 0;
        spawnTimer = 0f; spawnInterval = 1.0f;
        player.position = new Vector3(0f, 0.66f, 0f);
        cam.position = new Vector3(0f, 20f, -12f);
        attract = true; attractTimer = 0f; attractCen = Vector3.zero;
        SetAlpha(flashQuad, 0f); SetAlpha(tintQuad, 0f); damageFlash = 0f; igniteFlash = 0f;
        comboText.text = ""; banner.text = "";
        hint.text = "MOVE to drag a burning trail  ·  LOOP around husks to IGNITE  ·  drag / WASD";
        hudScore.gameObject.SetActive(true); hudStat.gameObject.SetActive(true);
        ApplyGrowth();
        RefreshHud();
    }

    void ApplyGrowth()
    {
        int s = Mathf.Min(spark, 16);
        cometVisual.localScale = Vector3.one * (1f + (s - 1) * 0.05f);
        if (cometLight) { cometLight.range = 13f + s * 0.7f; cometLight.intensity = 2.8f + s * 0.12f; }
    }

    // ===================================================================== update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, MAX_DT);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(0.0001f, Time.deltaTime), 0.1f);

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        ReadPointer();

        if (state == State.Playing) UpdatePlaying(dt);
        else if (state == State.Over) UpdateOver();

        UpdateNovas(dt);
        BuildWakeMesh();
        UpdateCamera(dt);
        UpdateVisualFx(dt);
        ptrWasDown = ptrDown;
    }

    // ---------------------------------------------------------------- input
    void ReadPointer()
    {
        ptrDown = false; ptrCur = Vector2.zero;
        if (Input.touchCount > 0)
        {
            var t = Input.GetTouch(0);
            ptrDown = t.phase != TouchPhase.Ended && t.phase != TouchPhase.Canceled;
            ptrCur = t.position;
        }
        else if (Input.GetMouseButton(0)) { ptrDown = true; ptrCur = (Vector2)Input.mousePosition; }
        else if (Input.GetMouseButtonUp(0)) { ptrCur = (Vector2)Input.mousePosition; }
        if (ptrDown && !ptrWasDown) ptrStart = ptrCur;
    }

    Vector3 MoveInput()
    {
        float kx = (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow) ? 1f : 0f)
                 - (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f);
        float kz = (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow) ? 1f : 0f)
                 - (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow) ? 1f : 0f);
        Vector3 kv = new Vector3(kx, 0f, kz);
        if (kv.sqrMagnitude > 0.01f) { attract = false; return Vector3.ClampMagnitude(kv, 1f); }

        if (ptrDown)
        {
            Vector2 d = ptrCur - ptrStart;
            float ref0 = Mathf.Min(Screen.width, Screen.height) * 0.16f;
            Vector3 v = new Vector3(d.x, 0f, d.y) / Mathf.Max(1f, ref0);
            if (v.sqrMagnitude > 0.0009f) { attract = false; return Vector3.ClampMagnitude(v, 1f); }
        }
        return Vector3.zero;
    }

    // ---------------------------------------------------------------- playing
    void UpdatePlaying(float dt)
    {
        runTime += dt;

        Vector3 mv = MoveInput();
        if (attract) mv = AttractMove(dt);
        if (mv.sqrMagnitude > 0.0001f)
        {
            player.position += mv * moveSpeed * dt;
            lastMoveDir = mv.normalized;
            Vector3 p = player.position; p.y = 0.66f;
            Vector2 fl = new Vector2(p.x, p.z);
            if (fl.magnitude > ARENA_R - 1.4f) { fl = fl.normalized * (ARENA_R - 1.4f); p.x = fl.x; p.z = fl.y; }
            player.position = p;
        }

        UpdateWakeNodes();
        BuildPath();
        DetectLoop();          // self-intersection -> ignite enclosed
        UpdateHusks(dt);       // move, separate, passive burn, contact damage
        SpawnDirector(dt);

        // loop chain / overburn decay
        if (loopChainTimer > 0f) { loopChainTimer -= dt; if (loopChainTimer <= 0f) loopChain = 0; }
        if (overburnTimer > 0f) { overburnTimer -= dt; if (overburnTimer <= 0f) overburn = false; }
        scoreMult = overburn ? 2f : 1f;

        RefreshHud();
        if (hp <= 0f) GameOver();
    }

    // ---------------------------------------------------------------- wake nodes
    void UpdateWakeNodes()
    {
        Vector2 pp = new Vector2(player.position.x, player.position.z);
        if (nodes.Count == 0) { nodes.Add(pp); nodeT.Add(runTime); return; }
        Vector2 last = nodes[nodes.Count - 1];
        if ((pp - last).sqrMagnitude >= NODE_STEP * NODE_STEP)
        {
            nodes.Add(pp); nodeT.Add(runTime);
            if (nodes.Count > MAX_NODES) { nodes.RemoveAt(0); nodeT.RemoveAt(0); }
        }
        // age off the tail
        while (nodes.Count > 2 && runTime - nodeT[0] > trailLife) { nodes.RemoveAt(0); nodeT.RemoveAt(0); }
    }

    // working polyline = committed nodes + live head (player), for burn + intersection + render
    void BuildPath()
    {
        path.Clear();
        for (int i = 0; i < nodes.Count; i++) path.Add(nodes[i]);
        Vector2 pp = new Vector2(player.position.x, player.position.z);
        if (path.Count == 0 || (pp - path[path.Count - 1]).sqrMagnitude > 0.0025f) path.Add(pp);
    }

    // ---------------------------------------------------------------- LOOP ignite (the hero mechanic)
    void DetectLoop()
    {
        int m = path.Count;
        if (m < 4) return;
        Vector2 a1 = path[m - 2], a2 = path[m - 1];   // newest segment (heading into the head)
        // test against older segments, skipping the two most-recent (they share the head vertex)
        for (int i = 0; i < m - 3; i++)
        {
            Vector2 b1 = path[i], b2 = path[i + 1];
            if (SegIntersect(a1, a2, b1, b2, out Vector2 x))
            {
                // enclosed polygon = intersection point + path[i+1 .. m-2] + head, closed back to x
                float area = LoopArea(i, x);
                if (area >= MIN_LOOP_AREA) Ignite(i, x, area);
                return;   // one loop per frame
            }
        }
    }

    float LoopArea(int i, Vector2 x)
    {
        // shoelace over polygon: x, path[i+1..m-1]
        int m = path.Count;
        float s = 0f;
        Vector2 prev = x;
        for (int k = i + 1; k < m; k++) { Vector2 c = path[k]; s += prev.x * c.y - c.x * prev.y; prev = c; }
        s += prev.x * x.y - x.x * prev.y;
        return Mathf.Abs(s) * 0.5f;
    }

    void Ignite(int i, Vector2 x, float area)
    {
        // gather polygon vertices into a temp for point-in-poly tests
        int m = path.Count;
        polyBuf.Clear();
        polyBuf.Add(x);
        for (int k = i + 1; k < m; k++) polyBuf.Add(path[k]);

        Vector2 cen = Vector2.zero;
        int enclosed = 0;
        int gained = 0;
        for (int j = husks.Count - 1; j >= 0; j--)
        {
            var e = husks[j];
            Vector2 hp2 = new Vector2(e.tr.position.x, e.tr.position.z);
            if (PointInPoly(hp2, polyBuf))
            {
                enclosed++;
                cen += hp2;
                float dmg = 90f + spark * 18f + (overburn ? 120f : 0f);
                DamageHusk(e, dmg);
                if (e.hp <= 0f) { KillHusk(e, true); gained++; }
            }
        }

        totalLoops++;
        loopChain++; loopChainTimer = 5f;
        if (loopChain >= 3) { overburn = true; overburnTimer = 5f; }

        // reward the ring itself even if it caught few — closing a loop always sparks a little
        xp += 2f + enclosed * 1.5f;
        score += Mathf.RoundToInt((15 + enclosed * 12) * scoreMult);
        while (xp >= xpNeed) SparkUp();

        // FX: nova burst from the loop centroid, warm screen flash, shake
        Vector3 c3 = (enclosed > 0) ? new Vector3(cen.x / enclosed, 0.5f, cen.y / enclosed)
                                    : new Vector3(x.x, 0.5f, x.y);
        float R = Mathf.Sqrt(area / Mathf.PI) + 1.5f;
        SpawnNova(c3, Mathf.Clamp(R, 2.5f, 12f), 0.45f, new Color(1f, 0.7f, 0.28f));
        igniteFlash = Mathf.Min(1f, 0.5f + enclosed * 0.06f);
        Juice.Shake(0.3f + Mathf.Min(0.5f, enclosed * 0.04f));
        Juice.Blip(520f, 0.08f, 0.3f); Juice.Blip(780f, 0.07f, 0.24f);
        if (enclosed >= 3) { Juice.Blip(1040f, 0.08f, 0.22f); }
        Juice.Score(c3);

        if (enclosed > 0)
        {
            banner.text = overburn ? ("OVERBURN  ENCIRCLE x" + enclosed) : ("ENCIRCLE  x" + enclosed);
            bannerTimer = 1.0f;
        }

        // spend the wake: the ring burned away. Re-seed from the head so a fresh trail starts.
        nodes.Clear(); nodeT.Clear();
        Vector2 pp = new Vector2(player.position.x, player.position.z);
        nodes.Add(pp); nodeT.Add(runTime);
    }

    readonly List<Vector2> polyBuf = new List<Vector2>(MAX_NODES + 2);

    static bool PointInPoly(Vector2 p, List<Vector2> poly)
    {
        int n = poly.Count; if (n < 3) return false;
        bool inside = false;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            Vector2 a = poly[i], b = poly[j];
            if (((a.y > p.y) != (b.y > p.y)) &&
                (p.x < (b.x - a.x) * (p.y - a.y) / ((b.y - a.y) + 1e-6f) + a.x))
                inside = !inside;
        }
        return inside;
    }

    // segment intersection (proper crossing). returns intersection point.
    static bool SegIntersect(Vector2 p1, Vector2 p2, Vector2 p3, Vector2 p4, out Vector2 hit)
    {
        hit = Vector2.zero;
        float d = (p2.x - p1.x) * (p4.y - p3.y) - (p2.y - p1.y) * (p4.x - p3.x);
        if (Mathf.Abs(d) < 1e-6f) return false;
        float t = ((p3.x - p1.x) * (p4.y - p3.y) - (p3.y - p1.y) * (p4.x - p3.x)) / d;
        float u = ((p3.x - p1.x) * (p2.y - p1.y) - (p3.y - p1.y) * (p2.x - p1.x)) / d;
        if (t < 0f || t > 1f || u < 0f || u > 1f) return false;
        hit = new Vector2(p1.x + t * (p2.x - p1.x), p1.y + t * (p2.y - p1.y));
        return true;
    }

    // ---------------------------------------------------------------- husks
    void SpawnDirector(float dt)
    {
        float mins = runTime / 60f;
        spawnInterval = Mathf.Max(0.14f, 0.85f - mins * 0.32f);
        int batch = 1 + Mathf.FloorToInt(mins * 3.0f);
        spawnTimer -= dt;
        if (spawnTimer <= 0f && husks.Count < MAX_ENEMY)
        {
            spawnTimer = spawnInterval;
            for (int i = 0; i < batch && husks.Count < MAX_ENEMY; i++) SpawnHusk(mins);
        }
    }

    void SpawnHusk(float mins)
    {
        int type = 0; float roll = Random.value;
        if (mins > 0.6f && roll < 0.30f) type = 1;      // darter
        if (mins > 0.9f && roll > 0.78f) type = 2;      // brute
        float hpScale = 1f + mins * 0.9f;

        var e = new Husk { type = type };
        PrimitiveType shape; Material mat; Color col;
        if (type == 1)      { e.maxhp = 14f; e.r = 0.5f;  e.speed = 6.6f; e.dmg = 9f;  e.val = 1.6f; shape = PrimitiveType.Sphere; mat = huskMat1; col = new Color(0.72f, 0.5f, 1f); }
        else if (type == 2) { e.maxhp = 120f;e.r = 1.15f; e.speed = 2.8f; e.dmg = 26f; e.val = 6f;   shape = PrimitiveType.Cube;   mat = huskMat2; col = new Color(0.32f, 0.42f, 0.85f); }
        else                { e.maxhp = 20f; e.r = 0.6f;  e.speed = 3.6f; e.dmg = 9f;  e.val = 1f;   shape = PrimitiveType.Cube;   mat = huskMat0; col = new Color(0.42f, 0.68f, 1f); }
        e.maxhp *= hpScale; e.hp = e.maxhp; e.baseCol = col;

        var g = GameObject.CreatePrimitive(shape);
        NoCollide(g);
        float s = e.r * 2f;
        e.baseScale = (type == 1) ? new Vector3(s, s, s) : new Vector3(s, s * 1.05f, s);
        g.transform.localScale = e.baseScale;
        g.transform.localRotation = Random.rotation;
        e.mat = new Material(mat);
        g.GetComponent<Renderer>().sharedMaterial = e.mat;

        float a = Random.value * Mathf.PI * 2f;
        Vector3 pos = player.position + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * SPAWN_RING;
        Vector2 fl = new Vector2(pos.x, pos.z);
        if (fl.magnitude > ARENA_R - 1.5f) fl = fl.normalized * (ARENA_R - 1.5f);
        g.transform.position = new Vector3(fl.x, 0.66f, fl.y);
        e.tr = g.transform;
        e.spin = Random.Range(30f, 90f) * (Random.value < 0.5f ? -1f : 1f);
        e.bob = Random.value * 6f;
        husks.Add(e);
    }

    void UpdateHusks(float dt)
    {
        int n = husks.Count;
        // pairwise separation
        for (int i = 0; i < n; i++)
        {
            var a = husks[i];
            for (int j = i + 1; j < n; j++)
            {
                var b = husks[j];
                Vector3 d = a.tr.position - b.tr.position; d.y = 0f;
                float min = a.r + b.r; float sq = d.sqrMagnitude;
                if (sq < min * min && sq > 0.0001f)
                {
                    float dist = Mathf.Sqrt(sq);
                    Vector3 push = d * ((min - dist) / dist * 0.5f);
                    a.tr.position += push; b.tr.position -= push;
                }
            }
        }

        float halfW = trailWidth * 0.5f;
        float dps = burnDps * (overburn ? 1.6f : 1f);
        float dmgAccum = 0f;
        for (int i = husks.Count - 1; i >= 0; i--)
        {
            var e = husks[i];
            Vector3 to = player.position - e.tr.position; to.y = 0f;
            float d = to.magnitude;
            Vector3 dir = d > 0.001f ? to / d : Vector3.forward;

            e.tr.position += dir * e.speed * dt;
            e.bob += dt * 3f;
            e.tr.Rotate(Vector3.up, e.spin * dt, Space.Self);

            // ---- passive WAKE burn: distance from husk to the trail polyline ----
            Vector2 hp2 = new Vector2(e.tr.position.x, e.tr.position.z);
            float band = halfW + e.r;
            float md = MinDistToPath(hp2);
            if (md <= band)
            {
                DamageHusk(e, dps * dt);
                e.burnGlow = 1f;
                if (e.hp <= 0f) { KillHusk(e, false); continue; }
            }

            // hit-flash / burn glow visual
            if (e.flash > 0f) { e.flash -= dt; e.tr.localScale = e.baseScale * (1f + Mathf.Max(0f, e.flash) * 2f); }
            else e.tr.localScale = e.baseScale;
            if (e.burnGlow > 0f)
            {
                e.burnGlow = Mathf.Max(0f, e.burnGlow - dt * 2.5f);
                SetBase(e.mat, Color.Lerp(e.baseCol, new Color(1f, 0.6f, 0.25f), e.burnGlow));
            }

            // contact damage to the comet core
            float rr = e.r + PLAYER_R;
            if (d <= rr)
            {
                dmgAccum += e.dmg * dt;
                e.tr.position -= dir * (rr - d) * 0.5f;
            }
        }
        if (dmgAccum > 0f && state == State.Playing)
        {
            hp -= dmgAccum;
            damageFlash = Mathf.Min(0.4f, damageFlash + dmgAccum * 0.045f);
            if (Time.frameCount % 12 == 0) Juice.Shake(0.18f);
        }
    }

    float MinDistToPath(Vector2 p)
    {
        int m = path.Count;
        if (m < 2) return float.MaxValue;
        float best = float.MaxValue;
        for (int i = 0; i < m - 1; i++)
        {
            float dd = DistPtSeg(p, path[i], path[i + 1]);
            if (dd < best) best = dd;
        }
        return best;
    }

    static float DistPtSeg(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a; float len2 = ab.sqrMagnitude;
        float t = len2 > 1e-6f ? Mathf.Clamp01(Vector2.Dot(p - a, ab) / len2) : 0f;
        Vector2 proj = a + ab * t;
        return (p - proj).magnitude;
    }

    void DamageHusk(Husk e, float dmg)
    {
        e.hp -= dmg;
        if (e.flash < 0.06f) e.flash = 0.06f;
    }

    void KillHusk(Husk e, bool byLoop)
    {
        Juice.Pop(e.tr.position, byLoop ? new Color(1f, 0.75f, 0.3f) : new Color(1f, 0.55f, 0.2f), e.type == 2 ? 16 : 9);
        Juice.Blip(e.type == 2 ? 300f : 640f, 0.05f, 0.18f);
        kills++;
        score += Mathf.RoundToInt((e.type == 2 ? 22 : 8) * scoreMult);
        xp += e.val;
        if (e.type == 2) Juice.Shake(0.24f);
        if (e.tr) Destroy(e.tr.gameObject);
        husks.Remove(e);
        while (xp >= xpNeed) SparkUp();
    }

    // ---------------------------------------------------------------- growth
    void SparkUp()
    {
        xp -= xpNeed;
        spark++;
        xpNeed = 8f + spark * 5.5f;
        trailLife  = Mathf.Min(3.7f, trailLife + 0.12f);   // longer wake
        trailWidth = Mathf.Min(2.2f, trailWidth + 0.11f);  // wider burn band
        burnDps    = Mathf.Min(78f, burnDps + 5.5f);       // hotter
        moveSpeed  = Mathf.Min(12.0f, moveSpeed + 0.14f);  // slightly faster brush
        maxHP      = Mathf.Min(200f, maxHP + 8f);
        hp = Mathf.Min(maxHP, hp + 8f);                    // small heal to reward growth
        ApplyGrowth();
        Juice.Score(player.position);
        Juice.Shake(0.28f);
        Juice.Blip(880f, 0.09f, 0.3f); Juice.Blip(1320f, 0.08f, 0.22f);
        banner.text = "SPARK  " + spark;
        bannerTimer = 1.0f;
    }

    // ---------------------------------------------------------------- nova rings
    void SpawnNova(Vector3 pos, float maxR, float life, Color col)
    {
        var ringGo = new GameObject("Nova");
        ringGo.AddComponent<MeshFilter>().sharedMesh = RingMesh(0.86f, 1.0f, 64);
        var mr = ringGo.AddComponent<MeshRenderer>();
        var nsh = Shader.Find("Sprites/Default"); if (nsh == null) nsh = Shader.Find("Universal Render Pipeline/Lit");
        mr.sharedMaterial = new Material(nsh) { color = col };
        ringGo.transform.position = new Vector3(pos.x, 0.06f, pos.z);
        novas.Add(new Nova { ring = ringGo.transform, r = 0.6f, maxR = maxR, life = life, maxLife = life });
    }

    void UpdateNovas(float dt)
    {
        for (int i = novas.Count - 1; i >= 0; i--)
        {
            var nv = novas[i];
            float k = 1f - nv.life / nv.maxLife;
            nv.r = Mathf.Lerp(0.6f, nv.maxR, Mathf.Sqrt(k));
            nv.life -= dt;
            nv.ring.localScale = new Vector3(nv.r, 1f, nv.r);
            SetAlpha(nv.ring, Mathf.Clamp01(nv.life / nv.maxLife));
            if (nv.life <= 0f) { if (nv.ring) Destroy(nv.ring.gameObject); novas.RemoveAt(i); }
        }
    }

    // ---------------------------------------------------------------- wake ribbon mesh
    void BuildWakeMesh()
    {
        vBuf.Clear(); cBuf.Clear(); tBuf.Clear();
        int m = path.Count;
        if (wakeMesh == null) return;
        if (m < 2) { wakeMesh.Clear(); return; }

        float baseHalf = trailWidth * 0.5f;
        Color hot = overburn ? new Color(1f, 0.95f, 0.7f) : new Color(1f, 0.72f, 0.28f);
        Color mid = overburn ? new Color(1f, 0.62f, 0.2f)  : new Color(1f, 0.42f, 0.12f);
        float y = 0.08f;

        for (int i = 0; i < m; i++)
        {
            Vector2 p = path[i];
            Vector2 tangent;
            if (i == 0) tangent = path[1] - path[0];
            else if (i == m - 1) tangent = path[m - 1] - path[m - 2];
            else tangent = path[i + 1] - path[i - 1];
            if (tangent.sqrMagnitude < 1e-6f) tangent = Vector2.right;
            tangent.Normalize();
            Vector2 perp = new Vector2(-tangent.y, tangent.x);

            // age fraction: newest (head) = 1 (hot), oldest tail = 0 (faded)
            float frac = (m <= 1) ? 1f : (float)i / (m - 1);
            // width tapers toward head (a comet tail: fat near the comet, thin tail) — actually
            // keep it fuller in the middle, tapering at the very tail so it reads as a stroke.
            float wfac = Mathf.Lerp(0.35f, 1f, frac);
            float hw = baseHalf * wfac;
            Vector3 c = new Vector3(p.x, y, p.y);
            Vector3 off = new Vector3(perp.x, 0f, perp.y) * hw;
            vBuf.Add(c + off);
            vBuf.Add(c - off);

            float a = Mathf.Lerp(0.05f, overburn ? 0.95f : 0.8f, frac);
            Color col = Color.Lerp(mid, hot, frac); col.a = a;
            cBuf.Add(col); cBuf.Add(col);
        }
        for (int i = 0; i < m - 1; i++)
        {
            int a = i * 2, b = (i + 1) * 2;
            tBuf.Add(a); tBuf.Add(a + 1); tBuf.Add(b);
            tBuf.Add(b); tBuf.Add(a + 1); tBuf.Add(b + 1);
        }
        wakeMesh.Clear();
        wakeMesh.SetVertices(vBuf);
        wakeMesh.SetColors(cBuf);
        wakeMesh.SetTriangles(tBuf, 0);
        wakeMesh.RecalculateBounds();
    }

    // ---------------------------------------------------------------- attract (idle demo)
    Vector3 AttractMove(float dt)
    {
        // idle demo: orbit the densest cluster in wide circles so the wake self-closes into loops,
        // and burn husks along the way. flee if getting mobbed.
        attractTimer -= dt;
        Vector3 cen = Vector3.zero; int cnt = 0; float mobbed = 0f;
        for (int i = 0; i < husks.Count; i++)
        {
            Vector3 d = husks[i].tr.position - player.position; d.y = 0f;
            float sq = d.sqrMagnitude;
            if (sq < 340f) { cen += husks[i].tr.position; cnt++; }
            if (sq < 6.0f) mobbed += 1f;
        }
        Vector3 dir;
        if (cnt > 0 && mobbed < 4f)
        {
            cen /= cnt; cen.y = 0f;
            attractCen = Vector3.Lerp(attractCen, cen, 0.03f);   // slow re-center so the ring can actually close
            attractAng += dt * 3.0f;           // orbit period ~2.1s < trailLife -> wake self-closes into loops
            Vector3 target = attractCen + new Vector3(Mathf.Cos(attractAng), 0f, Mathf.Sin(attractAng)) * attractR;
            dir = target - player.position; dir.y = 0f;
        }
        else
        {
            // wander / flee to open space
            if (attractTimer <= 0f) { attractTimer = Random.Range(0.6f, 1.3f); attractDir = Random.insideUnitSphere; attractDir.y = 0f; attractDir.Normalize(); }
            dir = attractDir;
        }
        Vector2 fl = new Vector2(player.position.x, player.position.z);
        if (fl.magnitude > ARENA_R - 8f) dir += new Vector3(-fl.x, 0f, -fl.y).normalized * 2f;
        dir.y = 0f;
        return dir.sqrMagnitude > 0.001f ? Vector3.ClampMagnitude(dir, 1f) : Vector3.zero;
    }

    // ---------------------------------------------------------------- game over
    void GameOver()
    {
        hp = 0f;
        state = State.Over;
        if (score > best) { best = score; PlayerPrefs.SetInt("emberloop_best", best); PlayerPrefs.Save(); }
        Juice.Lose();
        hudScore.gameObject.SetActive(false); hudStat.gameObject.SetActive(false);
        hint.text = "";
        banner.text = "BURNED OUT\nSPARK " + spark + "   ·   " + FmtTime(runTime) + "\nLOOPS " + totalLoops + "   ·   SCORE " + score + "\nBEST  " + best + "\n\nTAP / R  to reignite";
        bannerTimer = 999f;
        overTimer = 3f;
    }

    float overTimer;
    void UpdateOver()
    {
        if (Input.GetKeyDown(KeyCode.R) || (ptrDown && !ptrWasDown) || Input.GetKeyDown(KeyCode.Space))
            ResetRun();
        else if (attract) { overTimer -= Time.deltaTime; if (overTimer <= 0f) ResetRun(); }
    }

    // ---------------------------------------------------------------- camera
    void UpdateCamera(float dt)
    {
        if (camComp == null) return;
        AdjustHud();
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        float zoom = Mathf.Clamp(1.45f / aspect, 0.95f, 1.7f);
        Vector3 want = player.position + new Vector3(0f, 20f * zoom, -12f * zoom);
        cam.position = Vector3.SmoothDamp(cam.position, want, ref camVel, 0.12f);
        cam.rotation = Quaternion.Euler(58f, 0f, 0f);
    }

    // ---------------------------------------------------------------- fx + hud text
    float bannerTimer;
    void UpdateVisualFx(float dt)
    {
        damageFlash = Mathf.Max(0f, damageFlash - dt * 1.6f);
        igniteFlash = Mathf.Max(0f, igniteFlash - dt * 2.2f);
        SetAlpha(flashQuad, Mathf.Clamp01(damageFlash));

        var tr = tintQuad.GetComponent<Renderer>();
        float curA = tr.sharedMaterial.color.a;
        float targetA = Mathf.Max(igniteFlash * 0.22f, (overburn && state == State.Playing) ? 0.08f : 0f);
        SetAlpha(tintQuad, Mathf.MoveTowards(curA, targetA, dt * 3f));

        // comet living pulse
        if (cometVisual) cometVisual.localRotation = Quaternion.Euler(0f, Time.time * 24f, 0f);
        float pulse = 0.9f + Mathf.Sin(Time.time * 5f) * 0.1f + (overburn ? 0.12f : 0f);
        SetBase(cometCoreMat, new Color(1f, 0.95f, 0.8f) * Mathf.Clamp01(pulse + 0.06f));
        SetBase(cometShellMat, (overburn ? new Color(1f, 0.62f, 0.2f) : new Color(1f, 0.5f, 0.14f)) * Mathf.Clamp01(pulse));
        if (cometLight) cometLight.color = overburn ? new Color(1f, 0.78f, 0.4f) : new Color(1f, 0.66f, 0.3f);

        if (loopChain >= 2 && state == State.Playing)
        {
            comboText.text = (overburn ? "OVERBURN  x" : "LOOP  x") + loopChain;
            comboText.color = overburn ? new Color(1f, 0.85f, 0.4f) : new Color(1f, 0.72f, 0.32f);
            comboText.characterSize = (0.10f + Mathf.Clamp01(loopChainTimer / 5f) * 0.02f) * hudScale;
        }
        else comboText.text = "";

        if (bannerTimer > 0f && state == State.Playing)
        {
            bannerTimer -= dt;
            if (bannerTimer <= 0f) banner.text = "";
        }
        if (runTime > 7f && state == State.Playing) hint.text = "";

        if (showDbg && dbg)
            dbg.text = string.Format("fps {0:00}  state {1}  husks {2}  novas {3}  nodes {4}\nspark {5} life {6:0.0} wid {7:0.0} dps {8:0} spd {9:0.0}\nxp {10:0}/{11:0} loops {12} chain {13} over {14} mult x{15:0}\nhp {16:0}/{17:0} attract {18} spawnInt {19:0.00}",
                fps, state, husks.Count, novas.Count, nodes.Count,
                spark, trailLife, trailWidth, burnDps, moveSpeed,
                xp, xpNeed, totalLoops, loopChain, overburn, scoreMult,
                hp, maxHP, attract, spawnInterval);

        RefreshBars();
    }

    void RefreshHud()
    {
        if (hudScore) hudScore.text = "SCORE  " + score + "\nSPARK " + spark;
        if (hudStat) hudStat.text = FmtTime(runTime) + "\nLOOPS " + totalLoops + "\nBEST " + best;
    }

    static string FmtTime(float t)
    {
        int m = (int)(t / 60f), s = (int)(t % 60f);
        return string.Format("{0}:{1:00}", m, s);
    }
}
