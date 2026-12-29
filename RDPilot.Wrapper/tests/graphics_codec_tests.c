#include <freerdp/codec/h264.h>
#include <stdbool.h>
#include <stdio.h>

static bool unavailable;
static H264_CONTEXT* test_decoder_new(BOOL compressor)
{
    return unavailable ? NULL : h264_context_new(compressor);
}

#define h264_context_new test_decoder_new
#include "../freerdp_wrapper_graphics.c"
#undef h264_context_new
#include "../freerdp_wrapper_display.h"

#define CHECK(condition) do { if (!(condition)) { fprintf(stderr, "FAIL line %d: %s\n", __LINE__, #condition); return 1; } } while (0)

static UINT decode_result;
static bool decoded;
static gdiGfxSurface* test_surface;
static void* fake_get_surface(RdpgfxClientContext* context, UINT16 id)
{
    (void)context; (void)id;
    return test_surface;
}
static UINT fake_update(RdpgfxClientContext* context, UINT16 id, UINT32 count, const RECTANGLE_16* rects)
{
    (void)context; (void)id; (void)count; (void)rects;
    return CHANNEL_RC_OK;
}
static UINT fake_decode(RdpgfxClientContext* context, const RDPGFX_SURFACE_COMMAND* command)
{
    if (decoded && context->UpdateSurfaceArea) context->UpdateSurfaceArea(context, (UINT16)command->surfaceId, 0, NULL);
    return decode_result;
}

static UINT output_calls;
static UINT refresh_calls;
static BYTE output_allow;
static RECTANGLE_16 output_area;
static BOOL test_suppress_output(rdpContext* context, BYTE allow, const RECTANGLE_16* area)
{
    (void)context;
    if ((allow != 0) != (area != NULL)) return FALSE;
    output_calls++;
    output_allow = allow;
    if (area) output_area = *area;
    return TRUE;
}
static BOOL test_refresh_rect(rdpContext* context, BYTE count, const RECTANGLE_16* areas)
{
    (void)context;
    if (count != 1 || !areas || areas->right != 1279 || areas->bottom != 719) return FALSE;
    refresh_calls++;
    return TRUE;
}
static int test_output_visibility(void)
{
    freerdp instance = { 0 };
    rdpContext context = { 0 };
    rdpUpdate update = { 0 };
    rdp_session first = { 0 };
    rdp_session second = { 0 };
    instance.context = &context;
    context.update = &update;
    context.settings = freerdp_settings_new(0);
    CHECK(context.settings);
    freerdp_settings_set_uint32(context.settings, FreeRDP_DesktopWidth, 1280);
    freerdp_settings_set_uint32(context.settings, FreeRDP_DesktopHeight, 720);
    update.SuppressOutput = test_suppress_output;
    update.RefreshRect = test_refresh_rect;
    InitializeCriticalSection(&first.resize_lock);
    InitializeCriticalSection(&second.resize_lock);
    second.instance = &instance;
    rdp_session_set_output_enabled(&first, false);
    CHECK(wrapper_display_process_output_pending(&first));
    CHECK(first.output_state_pending && output_calls == 0);
    first.instance = &instance;
    CHECK(wrapper_display_process_output_pending(&first));
    CHECK(first.output_state_pending && output_calls == 0);
    first.output_received_frame = true;
    CHECK(wrapper_display_process_output_pending(&first));
    CHECK(output_calls == 1 && output_allow == 0 && first.output_suppressed_sent);
    CHECK(!second.output_suppressed_sent);
    rdp_session_set_output_enabled(&second, true);
    CHECK(wrapper_display_process_output_pending(&second));
    CHECK(output_calls == 1);
    rdp_session_set_output_enabled(&first, true);
    CHECK(wrapper_display_process_output_pending(&first));
    CHECK(output_calls == 2 && output_allow == 1 && refresh_calls == 1);
    CHECK(output_area.left == 0 && output_area.top == 0 && output_area.right == 1279 && output_area.bottom == 719);
    rdp_session_set_output_enabled(&first, false);
    rdp_session_set_output_enabled(&first, true);
    CHECK(wrapper_display_process_output_pending(&first));
    CHECK(output_calls == 2 && refresh_calls == 1);
    DeleteCriticalSection(&first.resize_lock);
    DeleteCriticalSection(&second.resize_lock);
    freerdp_settings_free(context.settings);
    return 0;
}

static int test_input_wakeup(void)
{
    rdp_session session = { 0 };
    InitializeCriticalSection(&session.input_lock);
    session.input_event = CreateEvent(NULL, TRUE, FALSE, NULL);
    CHECK(session.input_event);
    HANDLE unrelated = CreateEvent(NULL, TRUE, FALSE, NULL);
    CHECK(unrelated);
    HANDLE handles[] = { unrelated, session.input_event };
    CHECK(WaitForMultipleObjects(2, handles, FALSE, 0) == WAIT_TIMEOUT);
    for (UINT32 i = 0; i < 1000; i++)
    {
        rdp_session_send_keyboard_event(&session, 0, 0x1e);
        rdp_session_send_mouse_event(&session, 0x800, 12, 34);
        CHECK(WaitForMultipleObjects(2, handles, FALSE, 0) == WAIT_OBJECT_0 + 1);
        CHECK(WaitForSingleObject(unrelated, 0) == WAIT_TIMEOUT);
        input_batch batch;
        take_pending_input(&session, &batch);
        CHECK(batch.count == 2 && batch.dropped == 0);
        CHECK(batch.events[0].type == INPUT_EVENT_KEYBOARD && batch.events[0].code == 0x1e);
        CHECK(batch.events[1].type == INPUT_EVENT_MOUSE && batch.events[1].x == 12 && batch.events[1].y == 34);
        CHECK(WaitForSingleObject(session.input_event, 0) == WAIT_TIMEOUT);
    }
    CloseHandle(unrelated);
    CloseHandle(session.input_event);
    DeleteCriticalSection(&session.input_lock);
    return 0;
}

int main(void)
{
    CHECK(test_input_wakeup() == 0);
    CHECK(test_output_visibility() == 0);
    rdpSettings* settings = freerdp_settings_new(0);
    CHECK(settings);
    bool real_decoder = wrapper_graphics_decoder_available();
    wrapper_graphics_configure(settings, RENDERING_MODE_GFX_GDI, false);
    CHECK(freerdp_settings_get_bool(settings, FreeRDP_GfxH264) == real_decoder);
    CHECK(freerdp_settings_get_bool(settings, FreeRDP_GfxAVC444) == real_decoder);
    wrapper_graphics_configure(settings, RENDERING_MODE_GFX_GDI, true);
    CHECK(!freerdp_settings_get_bool(settings, FreeRDP_GfxH264));
    CHECK(!freerdp_settings_get_bool(settings, FreeRDP_GfxAVC444));
    CHECK(freerdp_settings_get_bool(settings, FreeRDP_GfxProgressive));
    CHECK(freerdp_settings_get_uint32(settings, FreeRDP_GfxCapsFilter) == 0);
    unavailable = true;
    CHECK(!wrapper_graphics_decoder_available());
    wrapper_graphics_configure(settings, RENDERING_MODE_GFX_GDI, false);
    CHECK(!freerdp_settings_get_bool(settings, FreeRDP_GfxH264));
    CHECK(!freerdp_settings_get_bool(settings, FreeRDP_GfxAVC444v2));
    CHECK(freerdp_settings_get_bool(settings, FreeRDP_GfxProgressive));
    unavailable = false;
    freerdp_settings_free(settings);

    rdp_session* session = calloc(1, sizeof(rdp_session));
    CHECK(session);
    wrapper_context context = { 0 };
    context.session = session;
    rdpGdi gdi = { 0 };
    gdi.context = &context.context;
    RdpgfxClientContext gfx = { 0 };
    gfx.custom = &gdi;
    gfx.SurfaceCommand = fake_decode;
    gfx.UpdateSurfaceArea = fake_update;
    session->gfx = &gfx;
    wrapper_graphics_monitor_decoder(session);
    wrapper_graphics_monitor_decoder(session);
    RDPGFX_AVC420_BITMAP_STREAM payload = { 0 };
    RDPGFX_SURFACE_COMMAND command = { 0 };
    command.codecId = RDPGFX_CODECID_AVC420;
    command.right = 64;
    command.bottom = 64;
    command.extra = &payload;
    decoded = true;
    CHECK(gfx.SurfaceCommand(&gfx, &command) == CHANNEL_RC_OK);
    CHECK(!session->h264_decode_failed);
    CHECK(gfx.UpdateSurfaceArea == fake_update);
    gfx.UpdateSurfaceArea = NULL;
    CHECK(gfx.SurfaceCommand(&gfx, &command) == CHANNEL_RC_OK);
    CHECK(!gfx.UpdateSurfaceArea);
    decoded = false;
    CHECK(gfx.SurfaceCommand(&gfx, &command) == ERROR_NOT_SUPPORTED);
    CHECK(session->h264_decode_failed);
    session->h264_decode_failed = 0;
    command.codecId = RDPGFX_CODECID_AVC444;
    CHECK(gfx.SurfaceCommand(&gfx, &command) == ERROR_NOT_SUPPORTED);
    CHECK(session->h264_decode_failed);
    session->h264_decode_failed = 0;
    command.codecId = RDPGFX_CODECID_AVC444v2;
    decode_result = ERROR_NOT_ENOUGH_MEMORY;
    CHECK(gfx.SurfaceCommand(&gfx, &command) == ERROR_NOT_SUPPORTED);
    CHECK(session->h264_decode_failed);
    session->h264_decode_failed = 0;
    command.codecId = RDPGFX_CODECID_UNCOMPRESSED;
    decode_result = ERROR_INVALID_DATA;
    CHECK(gfx.SurfaceCommand(&gfx, &command) == ERROR_INVALID_DATA);
    CHECK(!session->h264_decode_failed);
    command.codecId = RDPGFX_CODECID_AVC420;
    CHECK(gfx.SurfaceCommand(&gfx, &command) == ERROR_INVALID_DATA);
    CHECK(!session->h264_decode_failed);

    context.context.settings = freerdp_settings_new(0);
    CHECK(context.context.settings);
    freerdp_settings_set_uint32(context.context.settings, FreeRDP_DesktopWidth, 64);
    freerdp_settings_set_uint32(context.context.settings, FreeRDP_DesktopHeight, 64);
    freerdp_settings_set_bool(context.context.settings, FreeRDP_SoftwareGdi, TRUE);
    CHECK(gdi_graphics_pipeline_init(&gdi, &gfx));
    gfx.GetSurfaceData = fake_get_surface;
    wrapper_graphics_monitor_decoder(session);
    gdi.inGfxFrame = TRUE;
    gdiGfxSurface surface = { 0 };
    surface.width = surface.height = 64;
    surface.scanline = 64 * 4;
    surface.format = PIXEL_FORMAT_BGRX32;
    surface.data = calloc(64 * 64, 4);
    CHECK(surface.data);
    region16_init(&surface.invalidRegion);
    test_surface = &surface;
    BYTE pixels[64 * 64 * 4];
    memset(pixels, 0x42, sizeof(pixels));
    command.codecId = RDPGFX_CODECID_UNCOMPRESSED;
    command.format = PIXEL_FORMAT_BGRX32;
    command.width = command.height = 64;
    command.length = sizeof(pixels);
    command.data = pixels;
    CHECK(gfx.SurfaceCommand(&gfx, &command) == CHANNEL_RC_OK);
    CHECK(surface.data[0] == 0x42);
    CHECK(!session->h264_decode_failed);
    CHECK(!gfx.UpdateSurfaceArea);
    if (real_decoder)
    {
        BYTE invalid_packet[] = { 0, 0, 1, 0x65, 0xFF, 0xFF };
        RECTANGLE_16 rect = { 0, 0, 64, 64 };
        payload.data = invalid_packet;
        payload.length = sizeof(invalid_packet);
        payload.meta.numRegionRects = 1;
        payload.meta.regionRects = &rect;
        command.codecId = RDPGFX_CODECID_AVC420;
        CHECK(gfx.SurfaceCommand(&gfx, &command) == ERROR_NOT_SUPPORTED);
        CHECK(session->h264_decode_failed);
        CHECK(!gfx.UpdateSurfaceArea);
        session->h264_decode_failed = 0;
        wrapper_graphics_configure(context.context.settings, RENDERING_MODE_GFX_GDI, true);
        command.codecId = RDPGFX_CODECID_UNCOMPRESSED;
        memset(surface.data, 0, 64 * 64 * 4);
        CHECK(gfx.SurfaceCommand(&gfx, &command) == CHANNEL_RC_OK);
        CHECK(surface.data[0] == 0x42);
        CHECK(!session->h264_decode_failed);
    }
    h264_context_free(surface.h264);
    region16_uninit(&surface.invalidRegion);
    free(surface.data);
    gdi_graphics_pipeline_uninit(&gdi, &gfx);
    freerdp_settings_free(context.context.settings);
    free(session);
    printf("Graphics decoder tests passed; runtime H.264 decoder: %s\n", real_decoder ? "available" : "unavailable");
    return 0;
}
