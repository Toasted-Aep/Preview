// Storm: OpenUSD Hydra Storm (UsdImagingGLEngine over HgiGL) on a dedicated thread that owns a hidden window and a
// WGL OpenGL 4.5 (compatibility profile) context. Readback into RGBA16F is the guaranteed output path; when the driver exposes
// GL_EXT_memory_object_win32 + GL_EXT_semaphore_win32, frames can be rendered straight into a shared D3D12 texture.
// Every failure (no GL 4.5, missing Storm plug-in, driver errors) is reported as PV3D_E_UNAVAILABLE with a reason.

// garch/glApi.h must be included before anything that includes GL/gl.h.
#include <pxr/imaging/garch/glApi.h>

#include "internal.h"

#include <cstring>

#include <pxr/imaging/glf/simpleLight.h>
#include <pxr/imaging/glf/simpleMaterial.h>
#include <pxr/imaging/hd/renderDelegate.h>
#include <pxr/imaging/hdx/tokens.h>
#include <pxr/imaging/hgi/tokens.h>
#include <pxr/usd/usd/primRange.h>
#include <pxr/usd/usdGeom/metrics.h>
#include <pxr/usd/usdLux/domeLight.h>
#include <pxr/usd/usdLux/domeLight_1.h>
#include <pxr/usd/usdLux/lightAPI.h>
#include <pxr/usdImaging/usdImagingGL/engine.h>

#include <windows.h>

#include <condition_variable>
#include <deque>
#include <future>

namespace pv3d
{
namespace
{
// WGL_ARB_create_context / WGL_ARB_create_context_profile.
constexpr int kWglContextMajorVersion = 0x2091;
constexpr int kWglContextMinorVersion = 0x2092;
constexpr int kWglContextFlags = 0x2094;
constexpr int kWglContextProfileMask = 0x9126;
constexpr int kWglContextCoreProfileBit = 0x0001;
constexpr int kWglContextCompatibilityProfileBit = 0x0002;
using CreateContextAttribsProc = HGLRC(WINAPI*)(HDC, HGLRC, const int*);

const wchar_t* const kWindowClass = L"Pv3dStormWindow";

HINSTANCE ModuleInstance()
{
    HMODULE module = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCWSTR>(&ModuleInstance), &module);
    return module;
}

bool RegisterWindowClass()
{
    static const bool registered = [] {
        WNDCLASSEXW wc{};
        wc.cbSize = sizeof(wc);
        wc.style = CS_OWNDC;
        wc.lpfnWndProc = DefWindowProcW;
        wc.hInstance = ModuleInstance();
        wc.lpszClassName = kWindowClass;
        return RegisterClassExW(&wc) != 0 || GetLastError() == ERROR_CLASS_ALREADY_EXISTS;
    }();
    return registered;
}

/// A thread owning a hidden window and a current GL context; tasks run on it one at a time.
class GlThread
{
public:
    /// `shareRoot`: the asset guard root of the document this thread renders ("" = a local document).
    explicit GlThread(std::string shareRoot) : shareRoot_(std::move(shareRoot))
    {
        event_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        Require(event_ != nullptr, PV3D_E_UNAVAILABLE, "CreateEventW failed.");
        auto ready = std::make_shared<std::promise<void>>();
        std::future<void> started = ready->get_future();
        thread_ = std::thread([this, ready] { Main(*ready); });
        try
        {
            started.get();
        }
        catch (...)
        {
            thread_.join();
            CloseHandle(event_);
            throw;
        }
    }

    ~GlThread()
    {
        {
            std::lock_guard lock(mutex_);
            quit_ = true;
        }
        SetEvent(event_);
        if (thread_.joinable())
        {
            thread_.join();
        }
        CloseHandle(event_);
    }

    GlThread(const GlThread&) = delete;
    GlThread& operator=(const GlThread&) = delete;

    /// Runs `task` on the GL thread with the context current and waits; exceptions are rethrown here.
    void Run(const std::function<void()>& task)
    {
        auto promise = std::make_shared<std::promise<void>>();
        std::future<void> done = promise->get_future();
        {
            std::lock_guard lock(mutex_);
            queue_.emplace_back([this, task, promise] {
                try
                {
                    const CurrentDocumentScope document(shareRoot_);
                    RunContained(task);
                    promise->set_value();
                }
                catch (...)
                {
                    promise->set_exception(std::current_exception());
                }
            });
        }
        SetEvent(event_);
        done.get();
    }

    int Major() const noexcept { return major_; }
    int Minor() const noexcept { return minor_; }
    bool SharedTextureSupported() const noexcept { return shared_; }
    /// The adapter LUID of the GL device (GL_DEVICE_LUID_EXT); valid only when the interop extensions exist.
    bool AdapterLuid(uint32_t& low, int32_t& high) const noexcept
    {
        low = luidLow_;
        high = luidHigh_;
        return luidValid_;
    }
    const std::string& Renderer() const noexcept { return renderer_; }

private:
    void Main(std::promise<void>& ready)
    {
        try
        {
            CreateContext();
        }
        catch (...)
        {
            DestroyContext();
            ready.set_exception(std::current_exception());
            return;
        }
        ready.set_value();
        for (;;)
        {
            const DWORD wait = MsgWaitForMultipleObjects(1, &event_, FALSE, INFINITE, QS_ALLINPUT);
            if (wait == WAIT_OBJECT_0 + 1)
            {
                MSG msg;
                while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
                {
                    TranslateMessage(&msg);
                    DispatchMessageW(&msg);
                }
            }
            for (;;)
            {
                std::function<void()> task;
                {
                    std::lock_guard lock(mutex_);
                    if (queue_.empty())
                    {
                        break;
                    }
                    task = std::move(queue_.front());
                    queue_.pop_front();
                }
                task();
            }
            std::lock_guard lock(mutex_);
            if (quit_ && queue_.empty())
            {
                break;
            }
        }
        DestroyContext();
    }

    void CreateContext()
    {
        Require(RegisterWindowClass(), PV3D_E_UNAVAILABLE, "Cannot register the Storm window class.");
        window_ = CreateWindowExW(0, kWindowClass, L"Preview3DEngine Storm", WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN | WS_CLIPSIBLINGS, 0, 0, 16, 16, nullptr,
                                  nullptr, ModuleInstance(), nullptr);
        Require(window_ != nullptr, PV3D_E_UNAVAILABLE, "Cannot create the hidden Storm window.");
        dc_ = GetDC(window_);
        PIXELFORMATDESCRIPTOR pfd{};
        pfd.nSize = sizeof(pfd);
        pfd.nVersion = 1;
        pfd.dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER;
        pfd.iPixelType = PFD_TYPE_RGBA;
        pfd.cColorBits = 32;
        pfd.cAlphaBits = 8;
        pfd.cDepthBits = 24;
        pfd.cStencilBits = 8;
        pfd.iLayerType = PFD_MAIN_PLANE;
        const int format = ChoosePixelFormat(dc_, &pfd);
        Require(format != 0 && SetPixelFormat(dc_, format, &pfd), PV3D_E_UNAVAILABLE, "No OpenGL pixel format is available (no OpenGL driver).");
        HGLRC legacy = wglCreateContext(dc_);
        Require(legacy != nullptr && wglMakeCurrent(dc_, legacy), PV3D_E_UNAVAILABLE, "Cannot create an OpenGL context.");
        const auto createAttribs = reinterpret_cast<CreateContextAttribsProc>(reinterpret_cast<void*>(wglGetProcAddress("wglCreateContextAttribsARB")));
        if (createAttribs != nullptr)
        {
            // Compatibility first: HgiGL queries and restores compatibility-only state (GL_POINT_SMOOTH, GL_POINT_SPRITE,
            // ...) and draws nothing in a core-profile context on some drivers. usdview also runs Storm on a
            // compatibility context. Core is the fallback for drivers without a 4.5 compatibility profile.
            for (const int profile : {kWglContextCompatibilityProfileBit, kWglContextCoreProfileBit})
            {
                const int attributes[] = {kWglContextMajorVersion, 4, kWglContextMinorVersion, 5, kWglContextFlags, 0, kWglContextProfileMask, profile, 0};
                context_ = createAttribs(dc_, nullptr, attributes);
                if (context_ != nullptr)
                {
                    break;
                }
            }
        }
        wglMakeCurrent(nullptr, nullptr);
        wglDeleteContext(legacy);
        Require(context_ != nullptr, PV3D_E_UNAVAILABLE, "The OpenGL driver cannot create a 4.5 context (Storm needs OpenGL 4.5).");
        Require(wglMakeCurrent(dc_, context_), PV3D_E_UNAVAILABLE, "Cannot make the OpenGL 4.5 context current.");
        Require(GarchGLApiLoad(), PV3D_E_UNAVAILABLE, "Cannot load the OpenGL entry points.");
        glGetIntegerv(GL_MAJOR_VERSION, &major_);
        glGetIntegerv(GL_MINOR_VERSION, &minor_);
        const GLubyte* renderer = glGetString(GL_RENDERER);
        const GLubyte* vendor = glGetString(GL_VENDOR);
        const GLubyte* version = glGetString(GL_VERSION);
        renderer_ = std::string(vendor != nullptr ? reinterpret_cast<const char*>(vendor) : "?") + " " +
                    (renderer != nullptr ? reinterpret_cast<const char*>(renderer) : "?") + " (OpenGL " +
                    (version != nullptr ? reinterpret_cast<const char*>(version) : "?") + ")";
        Require(major_ > 4 || (major_ == 4 && minor_ >= 5), PV3D_E_UNAVAILABLE, "Storm needs OpenGL 4.5; the driver provides " + renderer_ + ".");
        shared_ = GARCH_GLAPI_HAS(EXT_memory_object) && GARCH_GLAPI_HAS(EXT_memory_object_win32) && GARCH_GLAPI_HAS(EXT_semaphore) &&
                  GARCH_GLAPI_HAS(EXT_semaphore_win32);
        if (shared_ && glGetUnsignedBytevEXT != nullptr)
        {
            // Shared D3D12 resources only import on the same adapter: callers compare this LUID with their device's.
            GLubyte luid[GL_LUID_SIZE_EXT] = {};
            glGetUnsignedBytevEXT(GL_DEVICE_LUID_EXT, luid);
            if (glGetError() == GL_NO_ERROR)
            {
                std::memcpy(&luidLow_, luid, sizeof(luidLow_));
                std::memcpy(&luidHigh_, luid + sizeof(luidLow_), sizeof(luidHigh_));
                luidValid_ = true;
            }
        }
    }

    void DestroyContext()
    {
        if (context_ != nullptr)
        {
            wglMakeCurrent(nullptr, nullptr);
            wglDeleteContext(context_);
            context_ = nullptr;
        }
        if (dc_ != nullptr)
        {
            ReleaseDC(window_, dc_);
            dc_ = nullptr;
        }
        if (window_ != nullptr)
        {
            DestroyWindow(window_);
            window_ = nullptr;
        }
    }

    const std::string shareRoot_;
    std::thread thread_;
    std::mutex mutex_;
    std::deque<std::function<void()>> queue_;
    HANDLE event_ = nullptr;
    bool quit_ = false;
    HWND window_ = nullptr;
    HDC dc_ = nullptr;
    HGLRC context_ = nullptr;
    GLint major_ = 0;
    GLint minor_ = 0;
    bool shared_ = false;
    bool luidValid_ = false;
    uint32_t luidLow_ = 0;
    int32_t luidHigh_ = 0;
    std::string renderer_;
};

std::string GlErrorText(GLenum error)
{
    char buffer[32];
    std::snprintf(buffer, sizeof(buffer), "0x%04X", static_cast<unsigned>(error));
    return buffer;
}

void DrainGlErrors()
{
    for (int i = 0; i < 32 && glGetError() != GL_NO_ERROR; ++i)
    {
    }
}

void RequireNoGlError(const char* what)
{
    const GLenum error = glGetError();
    Require(error == GL_NO_ERROR, PV3D_E_UNAVAILABLE, std::string(what) + " failed with OpenGL error " + GlErrorText(error) + ".");
}

/// A Storm renderer: GL thread + UsdImagingGLEngine + an RGBA16F framebuffer (all GL objects live on the GL thread).
struct StormState
{
    const StageState* owner = nullptr;
    std::thread::id ownerThread;
    UsdStageRefPtr stage;
    bool stageHasLights = false;
    bool stageHasDome = false;
    bool stageIsZUp = false;
    std::unique_ptr<GlThread> gl;
    std::unique_ptr<UsdImagingGLEngine> engine;
    GLuint fbo = 0;
    GLuint color = 0;
    GLuint depth = 0;
    int width = 0;
    int height = 0;
    // Shared D3D12 texture path (cached by handle).
    HANDLE sharedTextureHandle = nullptr;
    HANDLE sharedFenceHandle = nullptr;
    GLuint sharedMemory = 0;
    GLuint sharedTexture = 0;
    GLuint sharedFbo = 0;
    GLuint semaphore = 0;
    int sharedWidth = 0;
    int sharedHeight = 0;

    ~StormState()
    {
        if (gl)
        {
            try
            {
                gl->Run([this] {
                    ReleaseShared();
                    ReleaseFramebuffer();
                    engine.reset();
                });
            }
            catch (...)
            {
                // The context is going away; nothing else to release.
            }
            gl.reset();
        }
    }

    void ReleaseFramebuffer()
    {
        if (fbo != 0)
        {
            glDeleteFramebuffers(1, &fbo);
            glDeleteRenderbuffers(1, &color);
            glDeleteRenderbuffers(1, &depth);
            fbo = color = depth = 0;
        }
        width = height = 0;
    }

    void ReleaseShared()
    {
        if (sharedFbo != 0)
        {
            glDeleteFramebuffers(1, &sharedFbo);
            sharedFbo = 0;
        }
        if (sharedTexture != 0)
        {
            glDeleteTextures(1, &sharedTexture);
            sharedTexture = 0;
        }
        if (sharedMemory != 0)
        {
            glDeleteMemoryObjectsEXT(1, &sharedMemory);
            sharedMemory = 0;
        }
        if (semaphore != 0)
        {
            glDeleteSemaphoresEXT(1, &semaphore);
            semaphore = 0;
        }
        sharedTextureHandle = sharedFenceHandle = nullptr;
        sharedWidth = sharedHeight = 0;
    }

    void EnsureFramebuffer(int w, int h)
    {
        if (fbo != 0 && w == width && h == height)
        {
            return;
        }
        ReleaseFramebuffer();
        glGenFramebuffers(1, &fbo);
        glGenRenderbuffers(1, &color);
        glGenRenderbuffers(1, &depth);
        glBindRenderbuffer(GL_RENDERBUFFER, color);
        glRenderbufferStorage(GL_RENDERBUFFER, GL_RGBA16F, w, h);
        glBindRenderbuffer(GL_RENDERBUFFER, depth);
        glRenderbufferStorage(GL_RENDERBUFFER, GL_DEPTH24_STENCIL8, w, h);
        glBindRenderbuffer(GL_RENDERBUFFER, 0);
        glBindFramebuffer(GL_FRAMEBUFFER, fbo);
        glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, color);
        glFramebufferRenderbuffer(GL_FRAMEBUFFER, GL_DEPTH_STENCIL_ATTACHMENT, GL_RENDERBUFFER, depth);
        const GLenum status = glCheckFramebufferStatus(GL_FRAMEBUFFER);
        glBindFramebuffer(GL_FRAMEBUFFER, 0);
        Require(status == GL_FRAMEBUFFER_COMPLETE, PV3D_E_UNAVAILABLE, "The RGBA16F framebuffer is incomplete (" + GlErrorText(status) + ").");
        width = w;
        height = h;
    }

    UsdImagingGLRenderParams Params(double timeCode, const pv3d_storm_settings* settings) const
    {
        UsdImagingGLRenderParams params;
        params.frame = ToTimeCode(timeCode);
        params.colorCorrectionMode = HdxColorCorrectionTokens->disabled; // linear output for the RGBA16F canvas
        params.gammaCorrectColors = false;
        params.enableSceneMaterials = settings == nullptr || settings->enable_scene_materials != 0;
        params.enableSceneLights = true;
        params.enableLighting = settings == nullptr || settings->enable_lighting != 0;
        params.showGuides = settings != nullptr && settings->show_guides != 0;
        params.showRender = true;
        params.showProxy = false;
        const int complexity = settings != nullptr ? std::clamp(settings->complexity_level, 0, 3) : 0;
        params.complexity = 1.0f + 0.1f * static_cast<float>(complexity);
        params.clearColor = settings != nullptr ? GfVec4f(settings->clear_color[0], settings->clear_color[1], settings->clear_color[2], settings->clear_color[3])
                                                : GfVec4f(0.0f, 0.0f, 0.0f, 0.0f);
        params.highlight = settings != nullptr && settings->selection_count > 0;
        return params;
    }

    void ApplySettings(const pv3d_storm_settings* settings, const std::string& environment, const std::vector<std::string>& selection)
    {
        if (selection.empty())
        {
            engine->ClearSelected();
        }
        else
        {
            SdfPathVector paths;
            for (const std::string& path : selection)
            {
                if (SdfPath::IsValidPathString(path))
                {
                    paths.emplace_back(path);
                }
            }
            engine->SetSelected(paths);
            engine->SetSelectionColor(GfVec4f(1.0f, 0.8f, 0.0f, 0.5f));
        }
        const bool lighting = settings == nullptr || settings->enable_lighting != 0;
        const GfVec3f keyIrradiance = settings != nullptr ? GfVec3f(settings->key_light_irradiance) : GfVec3f(0.0f);
        const bool hasKey = keyIrradiance != GfVec3f(0.0f);
        if (lighting && (!environment.empty() || hasKey))
        {
            const GfMatrix4d worldFromMap = stageIsZUp ? GfMatrix4d().SetRotate(GfRotation(GfVec3d::XAxis(), 90.0)) : GfMatrix4d(1.0);
            GlfSimpleLightVector lights;
            if (!environment.empty() && !stageHasDome)
            {
                GlfSimpleLight dome;
                dome.SetIsDomeLight(true);
                dome.SetDomeLightTextureFile(SdfAssetPath(environment, environment));
                dome.SetTransform(worldFromMap);
                lights.push_back(dome);
            }
            if (hasKey)
            {
                // A light at infinity. Storm's simple lights carry the radiance of a white diffuse surface: E / pi.
                const GfVec3f towards = GfVec3f(worldFromMap.TransformDir(GfVec3d(GfVec3f(settings->key_light_direction))).GetNormalized());
                const GfVec3f radiance = keyIrradiance / static_cast<float>(M_PI);
                GlfSimpleLight key;
                key.SetPosition(GfVec4f(towards[0], towards[1], towards[2], 0.0f));
                key.SetAmbient(GfVec4f(0.0f, 0.0f, 0.0f, 1.0f));
                key.SetDiffuse(GfVec4f(radiance[0], radiance[1], radiance[2], 1.0f));
                key.SetSpecular(GfVec4f(radiance[0], radiance[1], radiance[2], 1.0f));
                lights.push_back(key);
            }
            GlfSimpleMaterial material; // for prims without a material: matte, as in the built-in renderer
            material.SetAmbient(GfVec4f(0.0f, 0.0f, 0.0f, 1.0f));
            material.SetSpecular(GfVec4f(0.0f, 0.0f, 0.0f, 1.0f));
            engine->SetLightingState(lights, material, GfVec4f(0.0f, 0.0f, 0.0f, 1.0f));
        }
        else if (lighting && !stageHasLights)
        {
            // A head light (camera-space) like usdview's default camera light.
            GlfSimpleLight light;
            light.SetIsCameraSpaceLight(true);
            light.SetPosition(GfVec4f(0.0f, 0.0f, 0.0f, 1.0f));
            light.SetAmbient(GfVec4f(0.0f, 0.0f, 0.0f, 1.0f));
            light.SetDiffuse(GfVec4f(1.0f, 1.0f, 1.0f, 1.0f));
            light.SetSpecular(GfVec4f(1.0f, 1.0f, 1.0f, 1.0f));
            GlfSimpleMaterial material;
            material.SetAmbient(GfVec4f(0.2f, 0.2f, 0.2f, 1.0f));
            material.SetSpecular(GfVec4f(0.1f, 0.1f, 0.1f, 1.0f));
            material.SetShininess(32.0);
            engine->SetLightingState(GlfSimpleLightVector{light}, material, GfVec4f(0.1f, 0.1f, 0.1f, 1.0f));
        }
        else
        {
            engine->SetLightingState(GlfSimpleLightVector{}, GlfSimpleMaterial(), GfVec4f(0.0f, 0.0f, 0.0f, 1.0f));
        }
    }

    /// Renders into the internal framebuffer (GL thread).
    void RenderFrame(int w, int h, const double* view, const double* projection, double timeCode, const pv3d_storm_settings* settings,
                     const std::string& environment, const std::vector<std::string>& selection)
    {
        DrainGlErrors();
        EnsureFramebuffer(w, h);
        const UsdImagingGLRenderParams params = Params(timeCode, settings);
        glBindFramebuffer(GL_FRAMEBUFFER, fbo);
        glViewport(0, 0, w, h);
        glClearColor(params.clearColor[0], params.clearColor[1], params.clearColor[2], params.clearColor[3]);
        glClearDepth(1.0);
        glClear(GL_COLOR_BUFFER_BIT | GL_DEPTH_BUFFER_BIT | GL_STENCIL_BUFFER_BIT);
        engine->SetRenderBufferSize(GfVec2i(w, h));
        engine->SetRenderViewport(GfVec4d(0.0, 0.0, w, h));
        engine->SetCameraState(LoadMatrix(view), LoadMatrix(projection));
        engine->SetPresentationOutput(HgiTokens->OpenGL, VtValue(static_cast<uint32_t>(fbo)));
        ApplySettings(settings, environment, selection);
        const UsdPrim root = stage->GetPseudoRoot();
        for (int pass = 0; pass < 32; ++pass)
        {
            engine->Render(root, params);
            if (engine->IsConverged())
            {
                break;
            }
        }
        glBindFramebuffer(GL_FRAMEBUFFER, fbo);
        RequireNoGlError("Storm rendering");
    }
};

HandleTable<StormState, HandleKind::Storm>& Storms()
{
    static auto* table = new HandleTable<StormState, HandleKind::Storm>();
    return *table;
}

std::shared_ptr<StormState> GetStorm(pv3d_storm handle)
{
    std::shared_ptr<StormState> storm = Storms().Get(handle);
    Require(storm->ownerThread == std::this_thread::get_id(), PV3D_E_WRONG_THREAD, "The Storm renderer belongs to another thread.");
    return storm;
}

void CreateEngine(StormState& storm)
{
    UsdImagingGLEngine::Parameters parameters;
    parameters.gpuEnabled = true;
    parameters.enableUsdDrawModes = true;
    DiagnosticCapture capture;
    storm.engine = std::make_unique<UsdImagingGLEngine>(parameters);
    const TfToken renderer = storm.engine->GetCurrentRendererId();
    if (renderer != TfToken("HdStormRendererPlugin"))
    {
        storm.engine.reset();
        std::string reason = "The Storm render delegate is not available (got '" + renderer.GetString() + "').";
        for (const std::string& message : capture.Messages())
        {
            reason += " " + message;
        }
        Fail(PV3D_E_UNAVAILABLE, reason);
    }
    // The caller draws the background; without this a dome light would paint its texture over it.
    storm.engine->SetRendererSetting(HdRenderSettingsTokens->domeLightCameraVisibility, VtValue(false));
}

void FindLights(StormState& storm)
{
    storm.stageIsZUp = UsdGeomGetStageUpAxis(storm.stage) == UsdGeomTokens->z;
    for (const UsdPrim& prim : storm.stage->Traverse())
    {
        storm.stageHasLights = storm.stageHasLights || prim.HasAPI<UsdLuxLightAPI>();
        storm.stageHasDome = storm.stageHasDome || prim.IsA<UsdLuxDomeLight>() || prim.IsA<UsdLuxDomeLight_1>();
    }
}

std::string EnvironmentOf(const pv3d_storm_settings* settings)
{
    return settings == nullptr || settings->environment_map == nullptr ? std::string() : std::string(settings->environment_map);
}

std::vector<std::string> SelectionOf(const pv3d_storm_settings* settings)
{
    if (settings == nullptr || settings->selection_count == 0)
    {
        return {};
    }
    return ParsePacked(settings->selection_paths, settings->selection_bytes, settings->selection_count);
}

void ValidateFrame(int32_t width, int32_t height, const double* view, const double* projection)
{
    Require(width > 0 && height > 0 && width <= 16384 && height <= 16384, PV3D_E_INVALID_ARGUMENT, "The frame size must be within 1..16384.");
    RequireArg(view, "view");
    RequireArg(projection, "projection");
    for (int i = 0; i < 16; ++i)
    {
        Require(std::isfinite(view[i]) && std::isfinite(projection[i]), PV3D_E_INVALID_ARGUMENT, "The view and projection matrices must be finite.");
    }
}

/// Probe result, computed once per process.
struct ProbeResult
{
    pv3d_storm_caps caps{};
    std::string text;
    bool luidValid = false;
    uint32_t luidLow = 0;
    int32_t luidHigh = 0;
};

ProbeResult RunProbe()
{
    ProbeResult result;
    try
    {
        auto storm = std::make_shared<StormState>();
        storm->gl = std::make_unique<GlThread>(std::string());
        storm->stage = UsdStage::CreateInMemory("pv3d-storm-probe.usda");
        result.caps.gl_major = storm->gl->Major();
        result.caps.gl_minor = storm->gl->Minor();
        result.caps.shared_texture = storm->gl->SharedTextureSupported() ? 1 : 0;
        result.luidValid = storm->gl->AdapterLuid(result.luidLow, result.luidHigh);
        storm->gl->Run([&] {
            CreateEngine(*storm);
            const double identity[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1};
            storm->RenderFrame(8, 8, identity, identity, std::nan(""), nullptr, {}, {});
            std::vector<uint16_t> pixels(8 * 8 * 4);
            glPixelStorei(GL_PACK_ALIGNMENT, 1);
            glReadPixels(0, 0, 8, 8, GL_RGBA, GL_HALF_FLOAT, pixels.data());
            RequireNoGlError("Reading the Storm frame");
        });
        result.caps.available = 1;
        result.text = storm->gl->Renderer();
    }
    catch (const Error& error)
    {
        result.caps.available = 0;
        result.caps.shared_texture = 0;
        result.text = error.what();
    }
    catch (const std::exception& ex)
    {
        result.caps.available = 0;
        result.caps.shared_texture = 0;
        result.text = std::string("Storm failed to initialise: ") + ex.what();
    }
    return result;
}

const ProbeResult& Probe()
{
    static const ProbeResult result = RunProbe();
    return result;
}

void ReadFrame(StormState& storm, int32_t width, int32_t height, uint16_t* out)
{
    std::vector<uint16_t> pixels(static_cast<size_t>(width) * height * 4);
    glBindFramebuffer(GL_READ_FRAMEBUFFER, storm.fbo);
    glReadBuffer(GL_COLOR_ATTACHMENT0);
    glPixelStorei(GL_PACK_ALIGNMENT, 1);
    glReadPixels(0, 0, width, height, GL_RGBA, GL_HALF_FLOAT, pixels.data());
    RequireNoGlError("Reading the Storm frame");
    // OpenGL rows run bottom to top; the ABI returns rows top to bottom.
    const size_t row = static_cast<size_t>(width) * 4;
    for (int32_t y = 0; y < height; ++y)
    {
        std::memcpy(out + static_cast<size_t>(y) * row, pixels.data() + static_cast<size_t>(height - 1 - y) * row, row * sizeof(uint16_t));
    }
}
} // namespace

void ReleaseStormsOf(const StageState* owner)
{
    for (const uint64_t handle : Storms().HandlesWhere([owner](const StormState& s) { return s.owner == owner; }))
    {
        Storms().Remove(handle);
    }
}

} // namespace pv3d

using namespace pv3d;

extern "C" {

PV3D_API pv3d_status pv3d_storm_probe(pv3d_storm_caps* outCaps, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_storm_probe", [&] {
        RequireInitialized();
        const ProbeResult& result = Probe();
        WriteText(result.text, text, capacity, required);
        if (outCaps != nullptr)
        {
            *outCaps = result.caps;
        }
    });
}

PV3D_API pv3d_status pv3d_storm_adapter_luid(uint32_t* outLowPart, int32_t* outHighPart) noexcept
{
    return Guarded("pv3d_storm_adapter_luid", [&] {
        RequireInitialized();
        RequireArg(outLowPart, "outLowPart");
        RequireArg(outHighPart, "outHighPart");
        *outLowPart = 0;
        *outHighPart = 0;
        const ProbeResult& result = Probe();
        Require(result.caps.available != 0 && result.caps.shared_texture != 0, PV3D_E_UNAVAILABLE,
                "The shared-texture path is unavailable: " + (result.caps.available != 0 ? std::string("no GL interop extensions") : result.text));
        Require(result.luidValid, PV3D_E_UNAVAILABLE, "The OpenGL driver does not report its adapter LUID (GL_DEVICE_LUID_EXT).");
        *outLowPart = result.luidLow;
        *outHighPart = result.luidHigh;
    });
}

PV3D_API pv3d_status pv3d_storm_create(pv3d_stage stage, pv3d_storm* outStorm) noexcept
{
    return Guarded("pv3d_storm_create", [&] {
        RequireArg(outStorm, "outStorm");
        *outStorm = PV3D_NULL_HANDLE;
        const std::shared_ptr<StageState> state = GetStage(stage);
        const ProbeResult& probe = Probe();
        Require(probe.caps.available != 0, PV3D_E_UNAVAILABLE, "Storm is unavailable: " + probe.text);
        auto storm = std::make_shared<StormState>();
        storm->owner = state.get();
        storm->ownerThread = std::this_thread::get_id();
        storm->stage = state->stage;
        FindLights(*storm);
        storm->gl = std::make_unique<GlThread>(state->shareRoot);
        storm->gl->Run([&] { CreateEngine(*storm); });
        *outStorm = Storms().Add(storm);
    });
}

PV3D_API pv3d_status pv3d_storm_render(pv3d_storm storm, int32_t width, int32_t height, const double view[16], const double projection[16], double timeCode, const pv3d_storm_settings* settings, uint16_t* outRgba16f, uint64_t capacity) noexcept
{
    return Guarded("pv3d_storm_render", [&] {
        const std::shared_ptr<StormState> state = GetStorm(storm);
        ValidateFrame(width, height, view, projection);
        RequireArg(outRgba16f, "outRgba16f");
        Require(capacity >= static_cast<uint64_t>(width) * height * 4, PV3D_E_BUFFER_TOO_SMALL, "The output buffer is too small.");
        const std::vector<std::string> selection = SelectionOf(settings);
        const std::string environment = EnvironmentOf(settings);
        state->gl->Run([&] {
            state->RenderFrame(width, height, view, projection, timeCode, settings, environment, selection);
            ReadFrame(*state, width, height, outRgba16f);
        });
    });
}

PV3D_API pv3d_status pv3d_storm_render_shared(pv3d_storm storm, void* sharedTextureNtHandle, uint64_t textureBytes, void* sharedFenceNtHandle, uint64_t waitValue, uint64_t signalValue, int32_t width, int32_t height, const double view[16], const double projection[16], double timeCode, const pv3d_storm_settings* settings) noexcept
{
    return Guarded("pv3d_storm_render_shared", [&] {
        const std::shared_ptr<StormState> state = GetStorm(storm);
        ValidateFrame(width, height, view, projection);
        Require(state->gl->SharedTextureSupported(), PV3D_E_UNAVAILABLE,
                "The OpenGL driver has no GL_EXT_memory_object_win32 / GL_EXT_semaphore_win32; use pv3d_storm_render.");
        RequireArg(sharedTextureNtHandle, "sharedTextureNtHandle");
        RequireArg(sharedFenceNtHandle, "sharedFenceNtHandle");
        Require(textureBytes > 0, PV3D_E_INVALID_ARGUMENT, "textureBytes must be the size of the shared allocation.");
        const std::vector<std::string> selection = SelectionOf(settings);
        const std::string environment = EnvironmentOf(settings);
        state->gl->Run([&] {
            DrainGlErrors();
            const HANDLE textureHandle = static_cast<HANDLE>(sharedTextureNtHandle);
            const HANDLE fenceHandle = static_cast<HANDLE>(sharedFenceNtHandle);
            if (state->sharedTextureHandle != textureHandle || state->sharedWidth != width || state->sharedHeight != height)
            {
                if (state->sharedFbo != 0)
                {
                    glDeleteFramebuffers(1, &state->sharedFbo);
                    glDeleteTextures(1, &state->sharedTexture);
                    glDeleteMemoryObjectsEXT(1, &state->sharedMemory);
                    state->sharedFbo = state->sharedTexture = state->sharedMemory = 0;
                }
                glCreateMemoryObjectsEXT(1, &state->sharedMemory);
                const GLint dedicated = GL_TRUE;
                glMemoryObjectParameterivEXT(state->sharedMemory, GL_DEDICATED_MEMORY_OBJECT_EXT, &dedicated);
                glImportMemoryWin32HandleEXT(state->sharedMemory, textureBytes, GL_HANDLE_TYPE_D3D12_RESOURCE_EXT, textureHandle);
                glCreateTextures(GL_TEXTURE_2D, 1, &state->sharedTexture);
                glTextureStorageMem2DEXT(state->sharedTexture, 1, GL_RGBA16F, width, height, state->sharedMemory, 0);
                glCreateFramebuffers(1, &state->sharedFbo);
                glNamedFramebufferTexture(state->sharedFbo, GL_COLOR_ATTACHMENT0, state->sharedTexture, 0);
                RequireNoGlError("Importing the shared D3D12 texture");
                Require(glCheckNamedFramebufferStatus(state->sharedFbo, GL_DRAW_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE, PV3D_E_UNAVAILABLE,
                        "The shared D3D12 texture cannot be used as an OpenGL render target.");
                state->sharedTextureHandle = textureHandle;
                state->sharedWidth = width;
                state->sharedHeight = height;
            }
            if (state->sharedFenceHandle != fenceHandle)
            {
                if (state->semaphore != 0)
                {
                    glDeleteSemaphoresEXT(1, &state->semaphore);
                }
                glGenSemaphoresEXT(1, &state->semaphore);
                glImportSemaphoreWin32HandleEXT(state->semaphore, GL_HANDLE_TYPE_D3D12_FENCE_EXT, fenceHandle);
                RequireNoGlError("Importing the shared D3D12 fence");
                state->sharedFenceHandle = fenceHandle;
            }
            GLenum layout = GL_LAYOUT_COLOR_ATTACHMENT_EXT;
            GLuint64 value = waitValue;
            glSemaphoreParameterui64vEXT(state->semaphore, GL_D3D12_FENCE_VALUE_EXT, &value);
            glWaitSemaphoreEXT(state->semaphore, 0, nullptr, 1, &state->sharedTexture, &layout);
            state->RenderFrame(width, height, view, projection, timeCode, settings, environment, selection);
            // Flip while copying: OpenGL rows run bottom to top, D3D12 rows top to bottom.
            glBlitNamedFramebuffer(state->fbo, state->sharedFbo, 0, 0, width, height, 0, height, width, 0, GL_COLOR_BUFFER_BIT, GL_NEAREST);
            value = signalValue;
            glSemaphoreParameterui64vEXT(state->semaphore, GL_D3D12_FENCE_VALUE_EXT, &value);
            glSignalSemaphoreEXT(state->semaphore, 0, nullptr, 1, &state->sharedTexture, &layout);
            glFlush();
            RequireNoGlError("Rendering into the shared D3D12 texture");
        });
    });
}

PV3D_API pv3d_status pv3d_storm_pick(pv3d_storm storm, int32_t width, int32_t height, int32_t x, int32_t y, const double view[16], const double projection[16], double timeCode, pv3d_pick_result* outResult, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_storm_pick", [&] {
        RequireArg(outResult, "outResult");
        const std::shared_ptr<StormState> state = GetStorm(storm);
        ValidateFrame(width, height, view, projection);
        Require(x >= 0 && y >= 0 && x < width && y < height, PV3D_E_INVALID_ARGUMENT, "The pick pixel is outside the view.");
        // Narrow the projection to a 3x3-pixel window around the pixel (row-vector convention: proj * pick).
        constexpr double region = 3.0;
        const double cx = (2.0 * (x + 0.5) / width) - 1.0;
        const double cy = 1.0 - (2.0 * (y + 0.5) / height);
        const double sx = width / region;
        const double sy = height / region;
        GfMatrix4d pick(1.0);
        pick[0][0] = sx;
        pick[1][1] = sy;
        pick[3][0] = -cx * sx;
        pick[3][1] = -cy * sy;
        const GfMatrix4d pickProjection = LoadMatrix(projection) * pick;
        pv3d_pick_result result{};
        result.instance_index = -1;
        SdfPath hitPath;
        SdfPath instancerPath;
        state->gl->Run([&] {
            DrainGlErrors();
            UsdImagingGLRenderParams params = state->Params(timeCode, nullptr);
            params.enableLighting = false;
            GfVec3d point;
            GfVec3d normal;
            int instance = -1;
            if (state->engine->TestIntersection(LoadMatrix(view), pickProjection, state->stage->GetPseudoRoot(), params, &point, &normal, &hitPath, &instancerPath,
                                                &instance))
            {
                result.hit = 1;
                result.instance_index = instance;
                for (int i = 0; i < 3; ++i)
                {
                    result.world_position[i] = point[i];
                    result.world_normal[i] = normal[i];
                }
            }
        });
        PackedStrings list;
        list.Add(result.hit != 0 ? hitPath.GetString() : std::string());
        list.Add(result.hit != 0 && !instancerPath.IsEmpty() ? instancerPath.GetString() : std::string());
        WritePacked(list, text, capacity, required, nullptr);
        *outResult = result;
    });
}

PV3D_API pv3d_status pv3d_storm_destroy(pv3d_storm storm) noexcept
{
    return Guarded("pv3d_storm_destroy", [&] {
        if (storm == PV3D_NULL_HANDLE)
        {
            return;
        }
        GetStorm(storm);
        Storms().Remove(storm);
    });
}

} // extern "C"
