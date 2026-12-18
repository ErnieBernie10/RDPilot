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

int main(void)
{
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
