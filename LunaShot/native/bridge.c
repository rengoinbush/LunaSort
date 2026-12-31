// LunaShotBridge: small ReShade add-on that only counts events and forwards one "save screenshot" request.
// Written for ReShade 6.6+ (API 18). It never changes effects, presets or the picture.
#include <windows.h>

#define EXPORT __declspec(dllexport)
EXPORT const char *NAME = "LunaShot";
EXPORT const char *DESCRIPTION = "Tells the LunaShot plugin when effects are loaded and when a screenshot is saved.";

enum { EV_INIT_RUNTIME = 9, EV_DESTROY_RUNTIME = 10, EV_PRESENT = 74, EV_RESHADE_PRESENT = 75, EV_FINISH_EFFECTS = 77, EV_RELOADED = 78, EV_SCREENSHOT = 82 };
// Slots checked against the ReShade headers with the MSVC class layout.
enum { SLOT_GET_HWND = 4, SLOT_GET_EFFECTS_STATE = 60, SLOT_SAVE_SCREENSHOT = 79 };

typedef struct {
    volatile LONG presents;             // frames ReShade finished on the game window
    volatile LONG inits;                // times ReShade was rebuilt (every resize)
    volatile LONG reloadsSinceInit;     // 1 = loading started, 2 or more = effects created
    volatile LONG presentsSinceReload;
    volatile LONG shotRequest;          // 0 = none, -1 = normal name, 1 and up = number added to the name
    volatile LONG shotsTaken;           // save call made
    volatile LONG shotsSaved;           // file written
    volatile LONG gameShotsDone;
    volatile LONG gameShotResult;
    volatile LONG pathSeq;              // odd while lastPath is being written
    char lastPath[1024];
} State;

static State g;
static HWND g_window;
static void **g_runtime; // ReShade's object for the game window, only used while drawing
static int g_waited;
static HMODULE g_reshade, g_self;
typedef BOOLEAN (*RegAddon)(void *, unsigned);
typedef void (*UnregAddon)(void *);
typedef void (*RegEvent)(unsigned, void *);

static int is_game(void **rt) {
    typedef void *(*GetHwnd)(void *);
    return rt && ((GetHwnd)(*(void ***)rt)[SLOT_GET_HWND])(rt) == (void *)g_window;
}
static void on_init(void **rt) {
    if (!is_game(rt)) return;
    InterlockedExchange(&g.reloadsSinceInit, 0);
    InterlockedExchange(&g.presentsSinceReload, 0);
    InterlockedIncrement(&g.inits);
}
static void on_reloaded(void **rt) {
    if (!is_game(rt)) return;
    InterlockedExchange(&g.presentsSinceReload, 0);
    InterlockedIncrement(&g.reloadsSinceInit);
}
// Takes the requested shot, if there is one.
static void take_shot(void **rt) {
    typedef void (*Save)(void *, const char *);
    LONG n = InterlockedExchange(&g.shotRequest, 0);
    if (!n) return;
    int numbered = n > 0;
    char num[8]; // "001"; ReShade puts a space in front of it
    int digits = n > 999 ? 5 : 3;
    for (int i = digits - 1; numbered && i >= 0; i--) { num[i] = (char)('0' + n % 10); n /= 10; }
    num[digits] = 0;
    g_waited = 0;
    ((Save)(*(void ***)rt)[SLOT_SAVE_SCREENSHOT])(rt, numbered ? num : NULL);
    InterlockedIncrement(&g.shotsTaken);
}
static int effects_on(void **rt) {
    typedef unsigned char (*Get)(void *);
    return ((Get)(*(void ***)rt)[SLOT_GET_EFFECTS_STATE])(rt) != 0;
}
// Before ReShade touches the frame. With effects off this is already the final picture.
static void on_before_present(void *queue, void **swapchain) {
    (void)queue;
    if (g_runtime && is_game(swapchain) && !effects_on(g_runtime)) take_shot(g_runtime);
}
// Right after the last effect and before ReShade draws its own text, the same moment as its screenshot key.
static void on_effects_done(void **rt) {
    if (is_game(rt)) take_shot(rt);
}
static void on_present(void **rt) {
    if (!is_game(rt)) return;
    g_runtime = rt;
    InterlockedIncrement(&g.presents);
    InterlockedIncrement(&g.presentsSinceReload);
    // Effects are on but none were drawn (still loading, or an empty preset): don't wait forever.
    if (g.shotRequest && ++g_waited > 3) take_shot(rt);
}
static void on_destroy(void **rt) {
    if (rt == g_runtime) g_runtime = NULL;
}
static void on_saved(void **rt, const char *path) {
    if (!is_game(rt)) return;
    InterlockedIncrement(&g.pathSeq);
    int i = 0;
    for (; path && path[i] && i < 1023; i++) g.lastPath[i] = path[i];
    g.lastPath[i] = 0;
    InterlockedIncrement(&g.pathSeq);
    InterlockedIncrement(&g.shotsSaved);
}

EXPORT State *LsState(void) { return &g; }
EXPORT void LsGameShotCallback(void *param, int code) {
    (void)param;
    InterlockedExchange(&g.gameShotResult, code);
    InterlockedIncrement(&g.gameShotsDone);
}
// 1 = connected, 0 = ReShade refused (older than 6.6, or the add-on is switched off), -1 = exports missing
EXPORT int LsAttach(HMODULE reshade, HWND window) {
    RegAddon reg = (RegAddon)(void *)GetProcAddress(reshade, "ReShadeRegisterAddon");
    RegEvent ev = (RegEvent)(void *)GetProcAddress(reshade, "ReShadeRegisterEvent");
    if (!reg || !ev) return -1;
    g_window = window;
    if (!reg(g_self, 18)) return 0;
    g_reshade = reshade;
    ev(EV_INIT_RUNTIME, (void *)on_init);
    ev(EV_DESTROY_RUNTIME, (void *)on_destroy);
    ev(EV_PRESENT, (void *)on_before_present);
    ev(EV_FINISH_EFFECTS, (void *)on_effects_done);
    ev(EV_RESHADE_PRESENT, (void *)on_present);
    ev(EV_RELOADED, (void *)on_reloaded);
    ev(EV_SCREENSHOT, (void *)on_saved);
    return 1;
}
EXPORT void LsDetach(void) {
    if (!g_reshade) return;
    UnregAddon un = (UnregAddon)(void *)GetProcAddress(g_reshade, "ReShadeUnregisterAddon");
    if (un) un(g_self); // also removes the event callbacks
    g_reshade = NULL;
    g_runtime = NULL;
}
BOOL WINAPI DllMain(HINSTANCE h, DWORD reason, LPVOID r) {
    (void)r;
    if (reason == DLL_PROCESS_ATTACH) { g_self = h; DisableThreadLibraryCalls(h); }
    return TRUE;
}
