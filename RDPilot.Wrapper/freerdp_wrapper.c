#include "freerdp_wrapper_internal.h"

static BOOL on_surface_bits(rdpContext* context, const SURFACE_BITS_COMMAND* cmd);
static BOOL on_end_paint(rdpContext* context);
static BOOL on_desktop_resize(rdpContext* context);
static bool is_graphics_pipeline_mode(rendering_mode mode);
static bool is_surface_renderer_mode(rendering_mode mode);
static UINT on_gfx_open(RdpgfxClientContext* context, BOOL* do_caps_advertise, BOOL* do_frame_acks);
static UINT on_gfx_caps_confirm(RdpgfxClientContext* context, const RDPGFX_CAPS_CONFIRM_PDU* capsConfirm);
static UINT on_gfx_surface_command(RdpgfxClientContext* context, const RDPGFX_SURFACE_COMMAND* cmd);
static UINT on_gfx_update_surface_area(RdpgfxClientContext* context, UINT16 surfaceId, UINT32 nrRects, const RECTANGLE_16* rects);
static UINT on_gfx_end_frame(RdpgfxClientContext* context, const RDPGFX_END_FRAME_PDU* endFrame);

rdp_session* session_from_context(rdpContext* context)
{
    if (!context) return NULL;
    return ((wrapper_context*)context)->session;
}

static void emit_status(rdp_session* session, int status, const connection_error* error)
{
    if (!session || !session->status_callback) return;
    session->status_callback(
        session,
        status,
        error ? error->code : 0,
        error ? error->name : NULL,
        error ? error->message : NULL);
}

static void capture_last_error(rdpContext* context, connection_error* error)
{
    if (!error) return;
    memset(error, 0, sizeof(connection_error));

    if (!context) return;

    error->code = freerdp_get_last_error(context);
    if (error->code != 0)
    {
        error->name = freerdp_get_last_error_name(error->code);
        error->message = freerdp_get_last_error_string(error->code);
    }
}

void log_channel_rc(const char* operation, UINT rc)
{
    if (rc != CHANNEL_RC_OK)
    {
        fprintf(stderr, "[CLIPRDR] %s failed rc=%u\n", operation, rc);
    }
}

static void log_native_frame_stats(rdp_session* session, UINT32 width, UINT32 height, size_t frame_bytes)
{
    if (!session) return;
    ULONGLONG now = GetTickCount64();
    if (session->perf_last_log_tick == 0)
    {
        session->perf_last_log_tick = now;
    }

    if (session->perf_last_frame_tick != 0)
    {
        UINT32 gap = (UINT32)(now - session->perf_last_frame_tick);
        session->perf_frame_gap_total_ms += gap;
        if (gap > session->perf_frame_gap_max_ms) session->perf_frame_gap_max_ms = gap;
    }
    session->perf_last_frame_tick = now;

    session->perf_frame_count++;
    session->perf_frame_bytes += frame_bytes;

    ULONGLONG elapsed = now - session->perf_last_log_tick;
    if (elapsed >= 1000)
    {
        double seconds = elapsed / 1000.0;
        double fps = session->perf_frame_count / seconds;
        double mib_per_sec = (session->perf_frame_bytes / 1048576.0) / seconds;
        double avg_gap = session->perf_frame_count > 1
            ? (double)session->perf_frame_gap_total_ms / (double)(session->perf_frame_count - 1)
            : 0.0;

        printf("[PERF_NATIVE] frames=%.1f/s dirtyFrame=%.1f MiB/s size=%ux%u avgGap=%.1fms maxGap=%ums\n",
               fps, mib_per_sec, width, height, avg_gap, session->perf_frame_gap_max_ms);

        session->perf_last_log_tick = now;
        session->perf_frame_count = 0;
        session->perf_frame_bytes = 0;
        session->perf_frame_gap_total_ms = 0;
        session->perf_frame_gap_max_ms = 0;
    }
}

static void emit_frame_data(rdp_session* session, BYTE* data, INT32 width, INT32 height, INT32 dirty_x, INT32 dirty_y, INT32 dirty_width, INT32 dirty_height, INT32 source_stride)
{
    if (!session || !session->callback || !data) return;
    if (width <= 0 || height <= 0) return;

    if (dirty_width <= 0 || dirty_height <= 0)
    {
        dirty_x = 0;
        dirty_y = 0;
        dirty_width = width;
        dirty_height = height;
    }

    if (dirty_x < 0)
    {
        dirty_width += dirty_x;
        dirty_x = 0;
    }

    if (dirty_y < 0)
    {
        dirty_height += dirty_y;
        dirty_y = 0;
    }

    if (dirty_x >= width || dirty_y >= height || dirty_width <= 0 || dirty_height <= 0) return;

    if (dirty_x + dirty_width > width) dirty_width = width - dirty_x;
    if (dirty_y + dirty_height > height) dirty_height = height - dirty_y;
    if (source_stride <= 0) source_stride = dirty_width * 4;

    log_native_frame_stats(session, (UINT32)width, (UINT32)height, (size_t)dirty_width * (size_t)dirty_height * 4u);
    session->callback(session, data, width, height, dirty_x, dirty_y, dirty_width, dirty_height, source_stride);
}

static void emit_frame(rdp_session* session, rdpGdi* gdi, INT32 dirty_x, INT32 dirty_y, INT32 dirty_width, INT32 dirty_height)
{
    if (!gdi || !gdi->primary_buffer) return;
    INT32 source_stride = gdi->width * 4;
    BYTE* data = (BYTE*)gdi->primary_buffer;
    if (dirty_x > 0 || dirty_y > 0)
    {
        data += dirty_y * source_stride + dirty_x * 4;
    }

    emit_frame_data(session, data, gdi->width, gdi->height, dirty_x, dirty_y, dirty_width, dirty_height, source_stride);
}

static BOOL resize_local_framebuffer(rdpContext* context, UINT32 width, UINT32 height)
{
    if (!context || !context->gdi) return TRUE;
    rdp_session* session = session_from_context(context);

    if (context->gdi->width == width && context->gdi->height == height) return TRUE;

    printf("[DEBUG] Local framebuffer resize: %ux%u\n", width, height);
    if (!gdi_resize(context->gdi, width, height))
    {
        fprintf(stderr, "Failed to resize local GDI framebuffer to %ux%u\n", width, height);
        return FALSE;
    }

    context->update->SurfaceBits = on_surface_bits;
    context->update->EndPaint = on_end_paint;
    context->update->DesktopResize = on_desktop_resize;

    if (session && session->callback && context->gdi->primary_buffer)
    {
        emit_frame(session, context->gdi, 0, 0, context->gdi->width, context->gdi->height);
    }

    return TRUE;
}

static void init_graphics_pipeline(rdpContext* context)
{
    rdp_session* session = session_from_context(context);
    if (!context || !context->gdi || !session || !session->gfx || !is_graphics_pipeline_mode(session->render_mode)) return;

    BOOL initialized = is_surface_renderer_mode(session->render_mode)
        ? gdi_graphics_pipeline_init_ex(context->gdi, session->gfx, NULL, NULL, on_gfx_update_surface_area)
        : gdi_graphics_pipeline_init(context->gdi, session->gfx);

    if (!initialized)
    {
        fprintf(stderr, "Failed to initialize RDPGFX GDI pipeline\n");
        return;
    }

    if (is_surface_renderer_mode(session->render_mode))
    {
        session->gfx_on_open = session->gfx->OnOpen;
        session->gfx->OnOpen = on_gfx_open;
        session->gfx_caps_confirm = session->gfx->CapsConfirm;
        session->gfx->CapsConfirm = on_gfx_caps_confirm;
        session->gfx_surface_command = session->gfx->SurfaceCommand;
        session->gfx->SurfaceCommand = on_gfx_surface_command;
        session->gfx_end_frame = session->gfx->EndFrame;
        session->gfx->EndFrame = on_gfx_end_frame;
    }

    printf("[DEBUG] RDPGFX GDI pipeline initialized surfaceRenderer=%s\n", is_surface_renderer_mode(session->render_mode) ? "true" : "false");
}

static UINT32 clamp_uint32(UINT32 value, UINT32 min, UINT32 max)
{
    if (value < min) return min;
    if (value > max) return max;
    return value;
}

static UINT32 physical_size_from_pixels(UINT32 pixels)
{
    return clamp_uint32((pixels * 254 + 375) / 750, DISPLAY_CONTROL_MIN_PHYSICAL_MONITOR_WIDTH,
                        DISPLAY_CONTROL_MAX_PHYSICAL_MONITOR_WIDTH);
}

char* duplicate_string(const char* text)
{
    if (!text) return NULL;

    size_t length = strlen(text) + 1;
    char* copy = malloc(length);
    if (copy)
    {
        memcpy(copy, text, length);
    }

    return copy;
}

static void normalize_resolution(UINT32* width, UINT32* height)
{
    *width = clamp_uint32(*width, DISPLAY_CONTROL_MIN_MONITOR_WIDTH, DISPLAY_CONTROL_MAX_MONITOR_WIDTH);
    *height = clamp_uint32(*height, DISPLAY_CONTROL_MIN_MONITOR_HEIGHT, DISPLAY_CONTROL_MAX_MONITOR_HEIGHT);
    *width -= *width % 2;
}

static UINT32 normalize_color_depth(int color_depth)
{
    return color_depth == 16 || color_depth == 24 || color_depth == 32 ? (UINT32)color_depth : 16;
}

static UINT32 normalize_connection_type(int connection_type)
{
    return connection_type >= CONNECTION_TYPE_MODEM && connection_type <= CONNECTION_TYPE_AUTODETECT
        ? (UINT32)connection_type
        : CONNECTION_TYPE_WAN;
}

static bool equals_ignore_case(const char* left, const char* right)
{
    if (!left || !right) return false;

    while (*left && *right)
    {
        if (tolower((unsigned char)*left) != tolower((unsigned char)*right)) return false;
        left++;
        right++;
    }

    return *left == '\0' && *right == '\0';
}

static rendering_mode get_configured_rendering_mode(void)
{
    const char* value = getenv("RDPILOT_RENDERING_MODE");
    if (!value || value[0] == '\0') return RENDERING_MODE_CLASSIC_GDI;

    if (equals_ignore_case(value, "rdpgfx-surface") ||
        equals_ignore_case(value, "rdpgfx_surface") ||
        equals_ignore_case(value, "gfx-surface") ||
        equals_ignore_case(value, "gfx_surface") ||
        equals_ignore_case(value, "surface-renderer") ||
        equals_ignore_case(value, "surface_renderer") ||
        equals_ignore_case(value, "surface"))
    {
        return RENDERING_MODE_RDPGFX_SURFACE;
    }

    if (equals_ignore_case(value, "gfx-gdi") ||
        equals_ignore_case(value, "rdpgfx") ||
        equals_ignore_case(value, "gfx") ||
        equals_ignore_case(value, "1") ||
        equals_ignore_case(value, "true"))
    {
        return RENDERING_MODE_GFX_GDI;
    }

    if (!equals_ignore_case(value, "classic-gdi") &&
        !equals_ignore_case(value, "gdi") &&
        !equals_ignore_case(value, "0") &&
        !equals_ignore_case(value, "false"))
    {
        fprintf(stderr, "[RENDER] Unknown RDPILOT_RENDERING_MODE='%s'; using classic-gdi\n", value);
    }

    return RENDERING_MODE_CLASSIC_GDI;
}

static const char* rendering_mode_name(rendering_mode mode)
{
    if (mode == RENDERING_MODE_RDPGFX_SURFACE) return "rdpgfx-surface";
    if (mode == RENDERING_MODE_GFX_GDI) return "gfx-gdi";
    return "classic-gdi";
}

static bool is_graphics_pipeline_mode(rendering_mode mode)
{
    return mode == RENDERING_MODE_GFX_GDI || mode == RENDERING_MODE_RDPGFX_SURFACE;
}

static bool is_surface_renderer_mode(rendering_mode mode)
{
    return mode == RENDERING_MODE_RDPGFX_SURFACE;
}

static const char* get_gfx_codec_policy(rendering_mode mode)
{
    const char* value = getenv("RDPILOT_GFX_CODEC_POLICY");
    if (value && value[0] != '\0') return value;

    return is_surface_renderer_mode(mode) ? "avc" : "sharp";
}

static bool env_bool_value(const char* value, bool default_value)
{
    if (!value || value[0] == '\0') return default_value;
    if (equals_ignore_case(value, "1") ||
        equals_ignore_case(value, "true") ||
        equals_ignore_case(value, "yes") ||
        equals_ignore_case(value, "on"))
    {
        return true;
    }

    if (equals_ignore_case(value, "0") ||
        equals_ignore_case(value, "false") ||
        equals_ignore_case(value, "no") ||
        equals_ignore_case(value, "off"))
    {
        return false;
    }

    return default_value;
}

static bool get_gfx_qoe_ack_enabled(rendering_mode mode)
{
    (void)mode;
    const char* value = getenv("RDPILOT_GFX_QOE_ACK");
    return env_bool_value(value, false);
}

static bool get_gfx_frame_ack_enabled(rendering_mode mode)
{
    (void)mode;
    const char* value = getenv("RDPILOT_GFX_FRAME_ACK");
    return env_bool_value(value, true);
}

static void configure_graphics_pipeline_settings(rdpSettings* settings, rendering_mode mode)
{
    if (!settings || !is_graphics_pipeline_mode(mode)) return;

    const char* policy = get_gfx_codec_policy(mode);
    if (equals_ignore_case(policy, "server") ||
        equals_ignore_case(policy, "default") ||
        equals_ignore_case(policy, "auto"))
    {
        return;
    }

    if (equals_ignore_case(policy, "avc") ||
        equals_ignore_case(policy, "video") ||
        equals_ignore_case(policy, "h264"))
    {
        freerdp_settings_set_uint32(settings, FreeRDP_GfxCapsFilter, 0);
        freerdp_settings_set_bool(settings, FreeRDP_GfxProgressive, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxProgressiveV2, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxH264, TRUE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxAVC444, TRUE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxAVC444v2, TRUE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxCodecAV1, FALSE);
        return;
    }

    if (equals_ignore_case(policy, "avc420") ||
        equals_ignore_case(policy, "h264-420") ||
        equals_ignore_case(policy, "h264_420"))
    {
        UINT32 caps_filter = 0;
#if defined(WITH_GFX_AV1)
        caps_filter = (1u << 0) | (1u << 1) | (1u << 3) | (1u << 4) | (1u << 5) |
                      (1u << 6) | (1u << 7) | (1u << 8) | (1u << 9) | (1u << 10) |
                      (1u << 11);
#else
        caps_filter = (1u << 0) | (1u << 2) | (1u << 3) | (1u << 4) | (1u << 5) |
                      (1u << 6) | (1u << 7) | (1u << 8) | (1u << 9) | (1u << 10);
#endif
        freerdp_settings_set_uint32(settings, FreeRDP_GfxCapsFilter, caps_filter);
        freerdp_settings_set_bool(settings, FreeRDP_GfxProgressive, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxProgressiveV2, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxH264, TRUE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxAVC444, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxAVC444v2, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxCodecAV1, FALSE);
        return;
    }

    UINT32 caps_filter = 0;
#if defined(WITH_GFX_AV1)
    caps_filter = (1u << 0) | (1u << 3) | (1u << 4) | (1u << 5) | (1u << 6) |
                  (1u << 7) | (1u << 8) | (1u << 9) | (1u << 10) | (1u << 11);
#else
    caps_filter = (1u << 2) | (1u << 3) | (1u << 4) | (1u << 5) | (1u << 6) |
                  (1u << 7) | (1u << 8) | (1u << 9) | (1u << 10);
#endif
    freerdp_settings_set_uint32(settings, FreeRDP_GfxCapsFilter, caps_filter);
    freerdp_settings_set_bool(settings, FreeRDP_GfxProgressive, FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_GfxProgressiveV2, FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_GfxH264, FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_GfxAVC444, FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_GfxAVC444v2, FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_GfxCodecAV1, FALSE);
}

static void log_keyboard_settings(const char* phase, rdpSettings* settings)
{
    if (!settings) return;

    printf("[KEYBOARD] phase=%s layout=0x%08X type=%u subtype=%u functionKeys=%u\n",
           phase,
           freerdp_settings_get_uint32(settings, FreeRDP_KeyboardLayout),
           freerdp_settings_get_uint32(settings, FreeRDP_KeyboardType),
           freerdp_settings_get_uint32(settings, FreeRDP_KeyboardSubType),
           freerdp_settings_get_uint32(settings, FreeRDP_KeyboardFunctionKey));
}

static UINT32 get_gdi_pixel_format(rendering_mode mode)
{
    return is_graphics_pipeline_mode(mode) ? PIXEL_FORMAT_BGRX32 : PIXEL_FORMAT_BGRA32;
}

static UINT32 build_performance_flags(const connection_params* params)
{
    UINT32 flags = PERF_DISABLE_CURSOR_SHADOW | PERF_DISABLE_CURSORSETTINGS;

    if (!params->desktop_wallpaper) flags |= PERF_DISABLE_WALLPAPER;
    if (!params->full_window_drag) flags |= PERF_DISABLE_FULLWINDOWDRAG;
    if (!params->menu_animations) flags |= PERF_DISABLE_MENUANIMATIONS;
    if (!params->themes) flags |= PERF_DISABLE_THEMING;

    return flags;
}

static void queue_resolution_update(rdp_session* session, UINT32 width, UINT32 height)
{
    if (!session) return;
    normalize_resolution(&width, &height);

    EnterCriticalSection(&session->resize_lock);
    if (width != session->target_width || height != session->target_height)
    {
        session->target_width = width;
        session->target_height = height;
        session->resize_pending = true;
        session->resize_queued_tick = GetTickCount64();
    }
    LeaveCriticalSection(&session->resize_lock);
}

static BOOL on_end_paint(rdpContext* context)
{
    rdp_session* session = session_from_context(context);
    if (!session || !session->callback) return TRUE;

    rdpGdi* gdi = context->gdi;
    if (gdi && gdi->primary_buffer) {
        HGDI_WND hwnd = gdi->primary && gdi->primary->hdc ? gdi->primary->hdc->hwnd : NULL;
        HGDI_RGN invalid = hwnd ? hwnd->invalid : NULL;
        if (invalid && !invalid->null)
        {
            emit_frame(session, gdi, invalid->x, invalid->y, invalid->w, invalid->h);
        }
        else if (is_surface_renderer_mode(session->render_mode))
        {
            return TRUE;
        }
        else
        {
            emit_frame(session, gdi, 0, 0, gdi->width, gdi->height);
        }
    }

    return TRUE;
}

static BOOL on_desktop_resize(rdpContext* context)
{
    if (!context || !context->gdi || !context->settings) return TRUE;

    UINT32 width = freerdp_settings_get_uint32(context->settings, FreeRDP_DesktopWidth);
    UINT32 height = freerdp_settings_get_uint32(context->settings, FreeRDP_DesktopHeight);
    printf("[DEBUG] Desktop Resize: %ux%u\n", width, height);

    if (!resize_local_framebuffer(context, width, height))
    {
        return FALSE;
    }

    return TRUE;
}

static UINT on_display_control_caps(DispClientContext* context, UINT32 maxNumMonitors,
                                    UINT32 maxMonitorAreaFactorA, UINT32 maxMonitorAreaFactorB)
{
    rdp_session* session = context ? (rdp_session*)context->custom : NULL;
    if (session) session->disp_ready = true;
    printf("[DEBUG] Display Control caps: maxMonitors=%u areaFactor=%ux%u\n",
           maxNumMonitors, maxMonitorAreaFactorA, maxMonitorAreaFactorB);
    return CHANNEL_RC_OK;
}

static void on_channel_connected(void* context, const ChannelConnectedEventArgs* e)
{
    printf("[DEBUG] Channel connected: %s\n", e->name);
    if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0)
    {
        rdp_session* session = session_from_context((rdpContext*)context);
        if (session) session->disp = (DispClientContext*)e->pInterface;
        if (session) session->disp_ready = false;
        if (session && session->disp)
        {
            session->disp->custom = session;
            session->disp->DisplayControlCaps = on_display_control_caps;
        }
        printf("Display Control channel connected\n");
    }
    else if (strcmp(e->name, "drdynvc") == 0)
    {
        printf("DVC manager connected\n");
    }
    else if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
    {
        rdp_session* session = session_from_context((rdpContext*)context);
        if (session) session->cliprdr = (CliprdrClientContext*)e->pInterface;
        if (session && session->cliprdr)
        {
            session->cliprdr->custom = session;
            session->cliprdr->ServerCapabilities = on_cliprdr_server_capabilities;
            session->cliprdr->MonitorReady = on_cliprdr_monitor_ready;
            session->cliprdr->ServerFormatList = on_cliprdr_server_format_list;
            session->cliprdr->ServerFormatDataRequest = on_cliprdr_server_format_data_request;
            session->cliprdr->ServerFormatDataResponse = on_cliprdr_server_format_data_response;
        }
        printf("[CLIPRDR] channel connected\n");
    }
    else if (strcmp(e->name, RDPGFX_DVC_CHANNEL_NAME) == 0)
    {
        rdp_session* session = session_from_context((rdpContext*)context);
        if (session) session->gfx = (RdpgfxClientContext*)e->pInterface;
        if (session && session->gfx) session->gfx->custom = session;
        init_graphics_pipeline((rdpContext*)context);
    }
}

static void on_channel_disconnected(void* context, const ChannelDisconnectedEventArgs* e)
{
    printf("[DEBUG] Channel disconnected: %s\n", e->name);
    rdp_session* session = session_from_context((rdpContext*)context);
    if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0)
    {
        if (session) session->disp = NULL;
        if (session) session->disp_ready = false;
    }
    else if (strcmp(e->name, RDPGFX_DVC_CHANNEL_NAME) == 0)
    {
        rdpContext* rdp_context = (rdpContext*)context;
        if (rdp_context && rdp_context->gdi && session && session->gfx && is_graphics_pipeline_mode(session->render_mode))
        {
            gdi_graphics_pipeline_uninit(rdp_context->gdi, session->gfx);
        }
        if (session)
        {
            session->gfx = NULL;
            session->gfx_on_open = NULL;
            session->gfx_caps_confirm = NULL;
            session->gfx_surface_command = NULL;
            session->gfx_end_frame = NULL;
            session->gfx_dirty_pending = false;
        }
    }
    else if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0)
    {
        if (session) session->cliprdr = NULL;
        printf("[CLIPRDR] channel disconnected\n");
    }
}

static void on_graphics_reset(void* context, const GraphicsResetEventArgs* e)
{
    rdpContext* rdp_context = (rdpContext*)context;
    rdp_session* session = session_from_context(rdp_context);
    UINT32 width = e && e->width != 0 ? e->width : freerdp_settings_get_uint32(rdp_context->settings, FreeRDP_DesktopWidth);
    UINT32 height = e && e->height != 0 ? e->height : freerdp_settings_get_uint32(rdp_context->settings, FreeRDP_DesktopHeight);
    printf("[DEBUG] Graphics Reset: %ux%u\n", width, height);

    if (session && is_graphics_pipeline_mode(session->render_mode))
    {
        return;
    }

    gdi_free(rdp_context->instance);
    if (!gdi_init(rdp_context->instance, get_gdi_pixel_format(session ? session->render_mode : RENDERING_MODE_CLASSIC_GDI)))
    {
        fprintf(stderr, "Failed to re-initialize GDI\n");
    }

    // After GDI re-init, we need to re-hook the callbacks
    rdp_context->update->SurfaceBits = on_surface_bits;
    rdp_context->update->EndPaint = on_end_paint;
    rdp_context->update->DesktopResize = on_desktop_resize;
    init_graphics_pipeline(rdp_context);
    resize_local_framebuffer(rdp_context, width, height);
}

static bool process_pending_resize(rdp_session* session)
{
    if (!session || !session->instance || !session->instance->context || !session->disp || !session->disp_ready) return true;

    UINT32 width = 0;
    UINT32 height = 0;
    ULONGLONG queued_tick = 0;
    EnterCriticalSection(&session->resize_lock);
    bool pending = session->resize_pending;
    if (pending)
    {
        width = session->target_width;
        height = session->target_height;
        queued_tick = session->resize_queued_tick;
    }
    LeaveCriticalSection(&session->resize_lock);

    if (!pending) return true;
    ULONGLONG now = GetTickCount64();
    if (queued_tick != 0 && now - queued_tick < RESIZE_QUIET_DELAY_MS) return true;

    if (width == session->last_sent_width && height == session->last_sent_height)
    {
        EnterCriticalSection(&session->resize_lock);
        if (session->target_width == width && session->target_height == height) session->resize_pending = false;
        LeaveCriticalSection(&session->resize_lock);
        return true;
    }

    if (session->last_resize_tick != 0 && now - session->last_resize_tick < RESIZE_MIN_DELAY_MS) return true;

    rdpSettings* settings = session->instance->context->settings;
    freerdp_settings_set_uint32(settings, FreeRDP_DesktopWidth, width);
    freerdp_settings_set_uint32(settings, FreeRDP_DesktopHeight, height);

    DISPLAY_CONTROL_MONITOR_LAYOUT layout;
    memset(&layout, 0, sizeof(layout));
    layout.Flags = DISPLAY_CONTROL_MONITOR_PRIMARY;
    layout.Top = 0;
    layout.Left = 0;
    layout.Width = width;
    layout.Height = height;
    layout.PhysicalWidth = physical_size_from_pixels(width);
    layout.PhysicalHeight = physical_size_from_pixels(height);
    layout.Orientation = ORIENTATION_LANDSCAPE;
    layout.DesktopScaleFactor = freerdp_settings_get_uint32(settings, FreeRDP_DesktopScaleFactor);
    layout.DeviceScaleFactor = freerdp_settings_get_uint32(settings, FreeRDP_DeviceScaleFactor);

    UINT rc = session->disp->SendMonitorLayout(session->disp, 1, &layout);
    if (rc != CHANNEL_RC_OK)
    {
        fprintf(stderr, "Failed to send monitor layout update %ux%u, rc=%u\n", width, height, rc);
        return true;
    }

    session->last_sent_width = width;
    session->last_sent_height = height;
    session->last_resize_tick = now;

    if (!is_graphics_pipeline_mode(session->render_mode) && !resize_local_framebuffer(session->instance->context, width, height))
    {
        return true;
    }

    EnterCriticalSection(&session->resize_lock);
    if (session->target_width == width && session->target_height == height) session->resize_pending = false;
    LeaveCriticalSection(&session->resize_lock);

    printf("Sent monitor layout update after debounce: %ux%u\n", width, height);
    return true;
}

static BOOL on_surface_bits(rdpContext* context,
                            const SURFACE_BITS_COMMAND* cmd)
{
    (void)context;
    (void)cmd;
    return TRUE;
}

static void log_gfx_decode_stats_if_due(rdp_session* session, UINT16 codec_id)
{
    if (!session) return;

    switch (codec_id)
    {
        case RDPGFX_CODECID_CLEARCODEC:
            session->perf_gfx_codec_clear++;
            break;
        case RDPGFX_CODECID_CAPROGRESSIVE:
        case RDPGFX_CODECID_CAPROGRESSIVE_V2:
            session->perf_gfx_codec_progressive++;
            break;
        case RDPGFX_CODECID_PLANAR:
            session->perf_gfx_codec_planar++;
            break;
        case RDPGFX_CODECID_AVC420:
        case RDPGFX_CODECID_AVC444:
        case RDPGFX_CODECID_AVC444v2:
            session->perf_gfx_codec_avc++;
            break;
        default:
            session->perf_gfx_codec_other++;
            break;
    }

    ULONGLONG now = GetTickCount64();
    if (session->perf_gfx_last_log_tick == 0) session->perf_gfx_last_log_tick = now;
    ULONGLONG elapsed = now - session->perf_gfx_last_log_tick;
    if (elapsed < 1000) return;

    double seconds = elapsed / 1000.0;
    double commands_per_second = session->perf_gfx_surface_command_count / seconds;
    double avg_decode_ms = session->perf_gfx_surface_command_count > 0
        ? (double)session->perf_gfx_decode_total_ms / (double)session->perf_gfx_surface_command_count
        : 0.0;
    printf("[PERF_GFX] commands=%.1f/s decodeAvg=%.2fms decodeMax=%ums codecs clear=%u progressive=%u planar=%u avc=%u other=%u last=%s\n",
           commands_per_second,
           avg_decode_ms,
           session->perf_gfx_decode_max_ms,
           session->perf_gfx_codec_clear,
           session->perf_gfx_codec_progressive,
           session->perf_gfx_codec_planar,
           session->perf_gfx_codec_avc,
           session->perf_gfx_codec_other,
           rdpgfx_get_codec_id_string(codec_id));

    session->perf_gfx_last_log_tick = now;
    session->perf_gfx_surface_command_count = 0;
    session->perf_gfx_codec_clear = 0;
    session->perf_gfx_codec_progressive = 0;
    session->perf_gfx_codec_planar = 0;
    session->perf_gfx_codec_avc = 0;
    session->perf_gfx_codec_other = 0;
    session->perf_gfx_decode_total_ms = 0;
    session->perf_gfx_decode_max_ms = 0;
}

static void log_loop_stats_if_due(rdp_session* session,
                                  UINT32 total_ms,
                                  UINT32 input_ms,
                                  UINT32 clipboard_ms,
                                  UINT32 check_fds_ms,
                                  UINT32 events_ms,
                                  UINT32 resize_ms)
{
    if (!session) return;

    ULONGLONG now = GetTickCount64();
    if (session->perf_loop_last_log_tick == 0) session->perf_loop_last_log_tick = now;

    session->perf_loop_count++;
    if (total_ms > 50) session->perf_loop_slow_count++;
    if (total_ms > session->perf_loop_max_total_ms) session->perf_loop_max_total_ms = total_ms;
    if (input_ms > session->perf_loop_max_input_ms) session->perf_loop_max_input_ms = input_ms;
    if (clipboard_ms > session->perf_loop_max_clipboard_ms) session->perf_loop_max_clipboard_ms = clipboard_ms;
    if (check_fds_ms > session->perf_loop_max_check_fds_ms) session->perf_loop_max_check_fds_ms = check_fds_ms;
    if (events_ms > session->perf_loop_max_events_ms) session->perf_loop_max_events_ms = events_ms;
    if (resize_ms > session->perf_loop_max_resize_ms) session->perf_loop_max_resize_ms = resize_ms;

    ULONGLONG elapsed = now - session->perf_loop_last_log_tick;
    if (elapsed < 1000) return;

    printf("[PERF_LOOP] loops=%u slow=%u maxTotal=%ums inputMax=%ums clipboardMax=%ums checkFdsMax=%ums eventsMax=%ums resizeMax=%ums\n",
           session->perf_loop_count,
           session->perf_loop_slow_count,
           session->perf_loop_max_total_ms,
           session->perf_loop_max_input_ms,
           session->perf_loop_max_clipboard_ms,
           session->perf_loop_max_check_fds_ms,
           session->perf_loop_max_events_ms,
           session->perf_loop_max_resize_ms);

    session->perf_loop_last_log_tick = now;
    session->perf_loop_count = 0;
    session->perf_loop_slow_count = 0;
    session->perf_loop_max_total_ms = 0;
    session->perf_loop_max_input_ms = 0;
    session->perf_loop_max_clipboard_ms = 0;
    session->perf_loop_max_check_fds_ms = 0;
    session->perf_loop_max_events_ms = 0;
    session->perf_loop_max_resize_ms = 0;
}

static UINT on_gfx_open(RdpgfxClientContext* context, BOOL* do_caps_advertise, BOOL* do_frame_acks)
{
    if (!context || !context->custom) return CHANNEL_RC_OK;

    rdpGdi* gdi = (rdpGdi*)context->custom;
    rdp_session* session = gdi && gdi->context ? session_from_context(gdi->context) : NULL;
    UINT rc = CHANNEL_RC_OK;
    if (session && session->gfx_on_open)
    {
        rc = session->gfx_on_open(context, do_caps_advertise, do_frame_acks);
        if (rc != CHANNEL_RC_OK) return rc;
    }

    if (session && do_frame_acks)
    {
        *do_frame_acks = get_gfx_frame_ack_enabled(session->render_mode) ? TRUE : FALSE;
    }

    return CHANNEL_RC_OK;
}

static const char* gfx_caps_version_name(UINT32 version)
{
    switch (version)
    {
        case RDPGFX_CAPVERSION_8:
            return "RDPGFX_CAPVERSION_8";
        case RDPGFX_CAPVERSION_81:
            return "RDPGFX_CAPVERSION_81";
        case RDPGFX_CAPVERSION_10:
            return "RDPGFX_CAPVERSION_10";
        case RDPGFX_CAPVERSION_101:
            return "RDPGFX_CAPVERSION_101";
        case RDPGFX_CAPVERSION_102:
            return "RDPGFX_CAPVERSION_102";
        case RDPGFX_CAPVERSION_103:
            return "RDPGFX_CAPVERSION_103";
        case RDPGFX_CAPVERSION_104:
            return "RDPGFX_CAPVERSION_104";
        case RDPGFX_CAPVERSION_105:
            return "RDPGFX_CAPVERSION_105";
        case RDPGFX_CAPVERSION_106:
            return "RDPGFX_CAPVERSION_106";
        case RDPGFX_CAPVERSION_106_ERR:
            return "RDPGFX_CAPVERSION_106_ERR";
        case RDPGFX_CAPVERSION_107:
            return "RDPGFX_CAPVERSION_107";
#if defined(RDPGFX_CAPVERSION_FRDP_1)
        case RDPGFX_CAPVERSION_FRDP_1:
            return "RDPGFX_CAPVERSION_FRDP_1";
#endif
        default:
            return "unknown";
    }
}

static UINT on_gfx_caps_confirm(RdpgfxClientContext* context, const RDPGFX_CAPS_CONFIRM_PDU* capsConfirm)
{
    if (!context || !context->custom) return CHANNEL_RC_OK;

    rdpGdi* gdi = (rdpGdi*)context->custom;
    rdp_session* session = gdi && gdi->context ? session_from_context(gdi->context) : NULL;
    if (capsConfirm && capsConfirm->capsSet)
    {
        printf("[RDPGFX] capsConfirm version=%s 0x%08X flags=0x%08X\n",
               gfx_caps_version_name(capsConfirm->capsSet->version),
               capsConfirm->capsSet->version,
               capsConfirm->capsSet->flags);
    }

    if (session && session->gfx_caps_confirm)
    {
        return session->gfx_caps_confirm(context, capsConfirm);
    }

    return CHANNEL_RC_OK;
}

static UINT on_gfx_surface_command(RdpgfxClientContext* context, const RDPGFX_SURFACE_COMMAND* cmd)
{
    if (!context || !context->custom || !cmd) return ERROR_INVALID_PARAMETER;

    rdpGdi* gdi = (rdpGdi*)context->custom;
    rdp_session* session = gdi && gdi->context ? session_from_context(gdi->context) : NULL;
    if (!session || !session->gfx_surface_command) return CHANNEL_RC_OK;

    ULONGLONG start = GetTickCount64();
    UINT rc = session->gfx_surface_command(context, cmd);
    UINT32 elapsed = (UINT32)(GetTickCount64() - start);

    session->perf_gfx_surface_command_count++;
    session->perf_gfx_decode_total_ms += elapsed;
    if (elapsed > session->perf_gfx_decode_max_ms) session->perf_gfx_decode_max_ms = elapsed;
    log_gfx_decode_stats_if_due(session, (UINT16)cmd->codecId);
    return rc;
}

static UINT on_gfx_update_surface_area(RdpgfxClientContext* context, UINT16 surfaceId, UINT32 nrRects, const RECTANGLE_16* rects)
{
    if (!context || !context->custom || !context->GetSurfaceData) return ERROR_INVALID_PARAMETER;
    if (nrRects == 0 || !rects) return CHANNEL_RC_OK;

    rdpGdi* gdi = (rdpGdi*)context->custom;
    rdp_session* session = gdi && gdi->context ? session_from_context(gdi->context) : NULL;
    gdiGfxSurface* surface = (gdiGfxSurface*)context->GetSurfaceData(context, surfaceId);
    if (!session || !surface) return CHANNEL_RC_OK;

    surface->handleInUpdateSurfaceArea = FALSE;
    if (!surface->outputMapped || surface->windowMapped || !surface->data) return CHANNEL_RC_OK;
    if (surface->outputTargetWidth != surface->mappedWidth || surface->outputTargetHeight != surface->mappedHeight) return CHANNEL_RC_OK;
    if (surface->format != PIXEL_FORMAT_BGRA32 && surface->format != PIXEL_FORMAT_BGRX32) return CHANNEL_RC_OK;

    for (UINT32 i = 0; i < nrRects; i++)
    {
        UINT32 left = rects[i].left;
        UINT32 top = rects[i].top;
        UINT32 right = rects[i].right;
        UINT32 bottom = rects[i].bottom;
        if (right <= left || bottom <= top) continue;

        if (right > surface->mappedWidth) right = surface->mappedWidth;
        if (bottom > surface->mappedHeight) bottom = surface->mappedHeight;
        if (right <= left || bottom <= top) continue;

        if (!session->gfx_dirty_pending || session->gfx_dirty_surface_id != surfaceId)
        {
            session->gfx_dirty_pending = true;
            session->gfx_dirty_surface_id = surfaceId;
            session->gfx_dirty_left = left;
            session->gfx_dirty_top = top;
            session->gfx_dirty_right = right;
            session->gfx_dirty_bottom = bottom;
        }
        else
        {
            if (left < session->gfx_dirty_left) session->gfx_dirty_left = left;
            if (top < session->gfx_dirty_top) session->gfx_dirty_top = top;
            if (right > session->gfx_dirty_right) session->gfx_dirty_right = right;
            if (bottom > session->gfx_dirty_bottom) session->gfx_dirty_bottom = bottom;
        }
    }

    surface->handleInUpdateSurfaceArea = TRUE;
    return CHANNEL_RC_OK;
}

static UINT on_gfx_end_frame(RdpgfxClientContext* context, const RDPGFX_END_FRAME_PDU* endFrame)
{
    if (!context || !context->custom) return CHANNEL_RC_OK;

    rdpGdi* gdi = (rdpGdi*)context->custom;
    rdp_session* session = gdi && gdi->context ? session_from_context(gdi->context) : NULL;
    UINT rc = session && session->gfx_end_frame ? session->gfx_end_frame(context, endFrame) : CHANNEL_RC_OK;
    if (!session || !session->gfx_dirty_pending || !context->GetSurfaceData) return rc;

    gdiGfxSurface* surface = (gdiGfxSurface*)context->GetSurfaceData(context, session->gfx_dirty_surface_id);
    if (surface && surface->data && surface->outputMapped && !surface->windowMapped)
    {
        UINT32 left = session->gfx_dirty_left;
        UINT32 top = session->gfx_dirty_top;
        UINT32 right = session->gfx_dirty_right;
        UINT32 bottom = session->gfx_dirty_bottom;
        if (right > left && bottom > top)
        {
            INT32 dirty_width = (INT32)(right - left);
            INT32 dirty_height = (INT32)(bottom - top);
            INT32 dest_x = (INT32)surface->outputOriginX + (INT32)left;
            INT32 dest_y = (INT32)surface->outputOriginY + (INT32)top;
            BYTE* data = surface->data + (size_t)top * surface->scanline + (size_t)left * 4u;
            emit_frame_data(session, data, gdi->width, gdi->height, dest_x, dest_y, dirty_width, dirty_height, (INT32)surface->scanline);
        }
    }

    session->gfx_dirty_pending = false;
    return rc;
}

static DWORD on_verify_certificate_ex(freerdp* instance, const char* host, UINT16 port,
                                      const char* common_name, const char* subject,
                                      const char* issuer, const char* fingerprint, DWORD flags)
{
    (void)flags;
    rdp_session* session = (instance && instance->context) ? session_from_context(instance->context) : NULL;
    if (!session || !session->certificate_decision_callback)
    {
        return 0;
    }

    return (DWORD)session->certificate_decision_callback(
        session,
        host,
        port,
        common_name,
        subject,
        issuer,
        fingerprint,
        0,
        NULL,
        NULL,
        NULL);
}

static DWORD on_verify_changed_certificate_ex(freerdp* instance, const char* host, UINT16 port,
                                              const char* common_name, const char* subject,
                                              const char* issuer, const char* new_fingerprint,
                                              const char* old_subject, const char* old_issuer,
                                              const char* old_fingerprint, DWORD flags)
{
    (void)flags;
    rdp_session* session = (instance && instance->context) ? session_from_context(instance->context) : NULL;
    if (!session || !session->certificate_decision_callback)
    {
        return 0;
    }

    return (DWORD)session->certificate_decision_callback(
        session,
        host,
        port,
        common_name,
        subject,
        issuer,
        new_fingerprint,
        1,
        old_subject,
        old_issuer,
        old_fingerprint);
}

static void cleanup_instance(rdp_session* session)
{
    if (!session || !session->instance) return;

    if (session->instance->context)
    {
        freerdp_context_free(session->instance);
    }

    freerdp_free(session->instance);
    session->instance = NULL;
    session->disp = NULL;
    session->cliprdr = NULL;
    session->gfx = NULL;
    session->gfx_on_open = NULL;
    session->gfx_caps_confirm = NULL;
    session->gfx_surface_command = NULL;
    session->gfx_end_frame = NULL;
    session->gfx_dirty_pending = false;
    session->disp_ready = false;
}

static void shutdown_instance(rdp_session* session)
{
    if (!session || !session->instance) return;

    if (session->connect_succeeded)
    {
        freerdp_disconnect(session->instance);
    }

    session->connect_succeeded = false;
    cleanup_instance(session);
}

static bool setup_instance(rdp_session* session, const connection_params* params, bool use_gateway)
{
    session->instance = freerdp_new();
    if (!session->instance) {
        fprintf(stderr, "Failed to create FreeRDP instance\n");
        return false;
    }

    session->instance->LoadChannels = freerdp_client_load_channels;
    session->instance->VerifyCertificateEx = on_verify_certificate_ex;
    session->instance->VerifyChangedCertificateEx = on_verify_changed_certificate_ex;
    session->instance->ContextSize = sizeof(wrapper_context);
    if (!freerdp_context_new(session->instance)) {
        fprintf(stderr, "Failed to create FreeRDP context\n");
        cleanup_instance(session);
        return false;
    }

    ((wrapper_context*)session->instance->context)->session = session;

    rdpSettings* settings = session->instance->context->settings;
    const char* server_hostname = use_gateway ? params->host : params->connect_host;
    printf("[DEBUG] Target host='%s' connectHost='%s' serverHostname='%s' port=%u gateway=%s\n",
           params->host,
           params->connect_host,
           server_hostname,
           DEFAULT_RDP_PORT,
           use_gateway ? "true" : "false");
    freerdp_settings_set_string(settings, FreeRDP_ServerHostname, server_hostname);
    freerdp_settings_set_string(settings, FreeRDP_UserSpecifiedServerName, params->host);
    freerdp_settings_set_string(settings, FreeRDP_CertificateName, params->host);
    freerdp_settings_set_uint32(settings, FreeRDP_ServerPort, DEFAULT_RDP_PORT);
    freerdp_settings_set_string(settings, FreeRDP_Domain, params->domain);
    freerdp_settings_set_string(settings, FreeRDP_Username, params->user);
    freerdp_settings_set_string(settings, FreeRDP_Password, params->password);

    freerdp_settings_set_uint32(settings, FreeRDP_TcpConnectTimeout, CONNECT_TIMEOUT_MS);
    freerdp_settings_set_uint32(settings, FreeRDP_AutoReconnectMaxRetries, 0);

    if (use_gateway && params->gateway_host[0] != '\0') {
        freerdp_settings_set_bool(settings, FreeRDP_GatewayEnabled, TRUE);
        freerdp_settings_set_string(settings, FreeRDP_GatewayHostname, params->gateway_host);
        freerdp_settings_set_string(settings, FreeRDP_GatewayDomain, params->gateway_domain);
        freerdp_settings_set_string(settings, FreeRDP_GatewayUsername, params->gateway_user);
        freerdp_settings_set_string(settings, FreeRDP_GatewayPassword, params->gateway_password);
        freerdp_settings_set_bool(settings, FreeRDP_GatewayUseSameCredentials, FALSE);

        // Use the standard HTTP transport flag which is widely supported and for now the only supported method.
        freerdp_settings_set_bool(settings, FreeRDP_GatewayHttpTransport, TRUE);
        freerdp_settings_set_bool(settings, FreeRDP_GatewayBypassLocal, FALSE);
    }
    else
    {
        freerdp_settings_set_bool(settings, FreeRDP_GatewayEnabled, FALSE);
    }

    freerdp_settings_set_bool(settings, FreeRDP_IgnoreCertificate, FALSE);

    // Disable FreeRDP's own window/UI creation
    freerdp_settings_set_uint32(settings, FreeRDP_OsMajorType, OSMAJORTYPE_WINDOWS);
    freerdp_settings_set_uint32(settings, FreeRDP_OsMinorType, OSMINORTYPE_WINDOWS_NT);
    freerdp_settings_set_bool(settings, FreeRDP_DeactivateClientDecoding, FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_SoftwareGdi, is_graphics_pipeline_mode(session->render_mode) ? FALSE : TRUE);
    freerdp_settings_set_bool(settings, FreeRDP_AutoReconnectionEnabled, TRUE);

    freerdp_settings_set_bool(settings, FreeRDP_SupportDynamicChannels, TRUE);
    freerdp_settings_set_bool(settings, FreeRDP_SupportDisplayControl, TRUE);
    freerdp_settings_set_bool(settings, FreeRDP_SupportMonitorLayoutPdu, TRUE);
    freerdp_settings_set_bool(settings, FreeRDP_SupportGraphicsPipeline,
                              is_graphics_pipeline_mode(session->render_mode) ? TRUE : FALSE);
    configure_graphics_pipeline_settings(settings, session->render_mode);
    if (is_graphics_pipeline_mode(session->render_mode))
    {
        bool frame_ack = get_gfx_frame_ack_enabled(session->render_mode);
        bool qoe_ack = get_gfx_qoe_ack_enabled(session->render_mode);
        freerdp_settings_set_bool(settings, FreeRDP_GfxSendQoeAck, qoe_ack ? TRUE : FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_GfxSuspendFrameAck, frame_ack ? FALSE : TRUE);
    }
    freerdp_settings_set_bool(settings, FreeRDP_DynamicResolutionUpdate, TRUE);
    freerdp_settings_set_bool(settings, FreeRDP_RedirectClipboard, TRUE);
    freerdp_settings_set_uint32(settings, FreeRDP_ClipboardFeatureMask,
                                CLIPRDR_FLAG_LOCAL_TO_REMOTE | CLIPRDR_FLAG_REMOTE_TO_LOCAL);
    freerdp_settings_set_bool(settings, FreeRDP_NlaSecurity, TRUE);
    freerdp_settings_set_bool(settings, FreeRDP_TlsSecurity, TRUE);
    freerdp_settings_set_bool(settings, FreeRDP_RdpSecurity, TRUE);
    freerdp_settings_set_bool(settings, FreeRDP_MstscCookieMode, TRUE);
    printf("[KEYBOARD] phase=requested layout=0x%08X\n", params->keyboard_layout);
    if (params->keyboard_layout != 0) freerdp_settings_set_uint32(settings, FreeRDP_KeyboardLayout, params->keyboard_layout);
    freerdp_settings_set_uint32(settings, FreeRDP_KeyboardType, WINPR_KBD_TYPE_IBM_ENHANCED);
    freerdp_settings_set_uint32(settings, FreeRDP_KeyboardSubType, 0);
    freerdp_settings_set_uint32(settings, FreeRDP_KeyboardFunctionKey, 12);
    log_keyboard_settings("configured", settings);
    freerdp_settings_set_bool(settings, FreeRDP_AudioPlayback, FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_DeviceRedirection, FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_CompressionEnabled, params->compression ? TRUE : FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_BitmapCacheEnabled, params->bitmap_cache ? TRUE : FALSE);
    freerdp_settings_set_bool(settings, FreeRDP_BitmapCachePersistEnabled, FALSE);
    if (is_graphics_pipeline_mode(session->render_mode))
    {
        freerdp_settings_set_uint32(settings, FreeRDP_ConnectionType, CONNECTION_TYPE_LAN);
        freerdp_settings_set_uint32(settings, FreeRDP_PerformanceFlags, 0);
        freerdp_settings_set_bool(settings, FreeRDP_DisableWallpaper, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_DisableFullWindowDrag, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_DisableMenuAnims, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_DisableThemes, FALSE);
        freerdp_settings_set_bool(settings, FreeRDP_AllowFontSmoothing, TRUE);
    }
    else
    {
        freerdp_settings_set_uint32(settings, FreeRDP_ConnectionType, normalize_connection_type(params->connection_type));
        freerdp_settings_set_uint32(settings, FreeRDP_PerformanceFlags, build_performance_flags(params));
        freerdp_settings_set_bool(settings, FreeRDP_DisableWallpaper, params->desktop_wallpaper ? FALSE : TRUE);
        freerdp_settings_set_bool(settings, FreeRDP_DisableFullWindowDrag, params->full_window_drag ? FALSE : TRUE);
        freerdp_settings_set_bool(settings, FreeRDP_DisableMenuAnims, params->menu_animations ? FALSE : TRUE);
        freerdp_settings_set_bool(settings, FreeRDP_DisableThemes, params->themes ? FALSE : TRUE);
        freerdp_settings_set_bool(settings, FreeRDP_AllowFontSmoothing, params->font_smoothing ? TRUE : FALSE);
    }

    printf("[RENDER] mode=%s supportGraphicsPipeline=%s\n",
           rendering_mode_name(session->render_mode),
           is_graphics_pipeline_mode(session->render_mode) ? "true" : "false");
    if (is_graphics_pipeline_mode(session->render_mode))
    {
        printf("[RENDER] gfxCodecPolicy=%s\n", get_gfx_codec_policy(session->render_mode));
        printf("[RENDER] gfxFrameAck=%s gfxQoeAck=%s\n",
               get_gfx_frame_ack_enabled(session->render_mode) ? "on" : "off",
               get_gfx_qoe_ack_enabled(session->render_mode) ? "on" : "off");
        printf("[RENDER] gfxCapsFilter=0x%08X\n",
               freerdp_settings_get_uint32(settings, FreeRDP_GfxCapsFilter));
    }
    printf("[RENDER] connectionType=%u performanceFlags=0x%08X\n",
           freerdp_settings_get_uint32(settings, FreeRDP_ConnectionType),
           freerdp_settings_get_uint32(settings, FreeRDP_PerformanceFlags));
    printf("[DEBUG] Channels set up, connecting...\n");
    freerdp_settings_set_string(settings, FreeRDP_ClientHostname, "RDPilot");

    UINT32 color_depth = normalize_color_depth(params->color_depth);
    if (is_graphics_pipeline_mode(session->render_mode) && color_depth < 32)
    {
        color_depth = 32;
    }
    freerdp_settings_set_uint32(settings, FreeRDP_ColorDepth, color_depth);
    printf("[RENDER] colorDepth=%u\n", color_depth);

    UINT32 desktop_width = (UINT32)params->width;
    UINT32 desktop_height = (UINT32)params->height;
    normalize_resolution(&desktop_width, &desktop_height);
    freerdp_settings_set_uint32(settings, FreeRDP_DesktopWidth, desktop_width);
    freerdp_settings_set_uint32(settings, FreeRDP_DesktopHeight, desktop_height);
    session->last_sent_width = desktop_width;
    session->last_sent_height = desktop_height;

    freerdp_settings_set_uint32(settings, FreeRDP_MonitorCount, 1);
    freerdp_settings_set_bool(settings, FreeRDP_UseMultimon, TRUE);

    rdpMonitor* monitors = calloc(1, sizeof(rdpMonitor));
    monitors[0].x = 0;
    monitors[0].y = 0;
    monitors[0].width = desktop_width;
    monitors[0].height = desktop_height;
    monitors[0].attributes.physicalWidth = physical_size_from_pixels(desktop_width);
    monitors[0].attributes.physicalHeight = physical_size_from_pixels(desktop_height);
    monitors[0].attributes.orientation = ORIENTATION_LANDSCAPE;
    monitors[0].attributes.desktopScaleFactor = 100;
    monitors[0].attributes.deviceScaleFactor = 100;
    monitors[0].is_primary = TRUE;

    freerdp_settings_set_pointer_len(settings, FreeRDP_MonitorDefArray, monitors, 1);
    freerdp_settings_set_uint32(settings, FreeRDP_MonitorCount, 1);
    free(monitors);

    freerdp_settings_set_bool(settings, FreeRDP_Fullscreen, FALSE);

    PubSub_SubscribeChannelConnected(session->instance->context->pubSub, on_channel_connected);
    PubSub_SubscribeChannelDisconnected(session->instance->context->pubSub, on_channel_disconnected);
    PubSub_SubscribeGraphicsReset(session->instance->context->pubSub, on_graphics_reset);
    printf("[DEBUG] Subscribed to Channel events\n");

    return true;
}

static bool connect_attempt(rdp_session* session, const connection_params* params, bool use_gateway, connection_error* error)
{
    if (error) memset(error, 0, sizeof(connection_error));

    if (!setup_instance(session, params, use_gateway))
    {
        if (error)
        {
            error->name = "WRAPPER_SETUP_FAILED";
            error->message = "Failed to initialize the RDP client before connecting.";
        }
        return false;
    }

    printf("[DEBUG] Connecting %s gateway...\n", use_gateway ? "with" : "without");
    if (!freerdp_connect(session->instance)) {
        fprintf(stderr, "Failed to connect %s gateway\n", use_gateway ? "with" : "without");
        capture_last_error(session->instance->context, error);
        session->connect_succeeded = false;
        cleanup_instance(session);
        return false;
    }

    session->connect_succeeded = true;
    if (session->instance && session->instance->context)
    {
        log_keyboard_settings("connected", session->instance->context->settings);
    }
    return true;
}

static DWORD WINAPI rdp_thread_func(LPVOID lpParam) {
    connection_params* params = (connection_params*)lpParam;
    rdp_session* session = params->session;

    if (freerdp_register_addin_provider(freerdp_channels_load_static_addin_entry, 0) != CHANNEL_RC_OK)
    {
        fprintf(stderr, "Failed to register FreeRDP static addin provider\n");
        free(params);
        session->running = false;
        connection_error error = { 0, "WRAPPER_ADDIN_PROVIDER_FAILED", "Failed to register FreeRDP static addin provider." };
        emit_status(session, 2, &error);
        return 1;
    }

    bool has_gateway = params->gateway_host[0] != '\0';
    connection_error error;
    connection_error direct_error;
    bool connected = connect_attempt(session, params, false, &error);
    if (!connected)
    {
        direct_error = error;
    }

    if (!connected && has_gateway && session->running)
    {
        connected = connect_attempt(session, params, true, &error);
    }

    if (!connected) {
        fprintf(stderr, "Failed to connect\n");
        free(params);
        session->running = false;
        if (has_gateway && direct_error.name && error.name)
        {
            char combined_message[1024] = { 0 };
            const char* direct_message = direct_error.message ? direct_error.message : "Unknown direct connection error.";
            const char* gateway_message = error.message ? error.message : "Unknown gateway connection error.";
            snprintf(combined_message, sizeof(combined_message),
                     "Direct connection failed: %s Gateway connection failed: %s",
                     direct_message, gateway_message);
            connection_error combined_error = {
                error.code,
                "WRAPPER_DIRECT_AND_GATEWAY_FAILED",
                combined_message,
            };
            emit_status(session, 2, &combined_error);
            return 1;
        }

        emit_status(session, 2, &error);
        return 1;
    }

    emit_status(session, 1, NULL);

    gdi_init(session->instance, get_gdi_pixel_format(session->render_mode));

    // Hook callbacks after GDI init as it might override them
    session->instance->context->update->SurfaceBits = on_surface_bits;
    session->instance->context->update->EndPaint = on_end_paint;
    session->instance->context->update->DesktopResize = on_desktop_resize;
    init_graphics_pipeline(session->instance->context);

    free(params);

    while (session->running) {
        ULONGLONG loop_start = GetTickCount64();

        ULONGLONG phase_start = GetTickCount64();
        process_pending_input(session);
        UINT32 input_ms = (UINT32)(GetTickCount64() - phase_start);

        phase_start = GetTickCount64();
        process_pending_clipboard(session);
        UINT32 clipboard_ms = (UINT32)(GetTickCount64() - phase_start);

        phase_start = GetTickCount64();
        if (!freerdp_check_fds(session->instance)) {
            UINT32 check_fds_ms = (UINT32)(GetTickCount64() - phase_start);
            log_loop_stats_if_due(session,
                                  (UINT32)(GetTickCount64() - loop_start),
                                  input_ms,
                                  clipboard_ms,
                                  check_fds_ms,
                                  0,
                                  0);
            // If check_fds fails, it might be a temporary state or a disconnect
            if (freerdp_get_last_error(session->instance->context) == 0) {
                Sleep(10);
                continue;
            }
            break;
        }
        UINT32 check_fds_ms = (UINT32)(GetTickCount64() - phase_start);

        // Handle channel events
        phase_start = GetTickCount64();
        HANDLE eventHandles[64];
        DWORD eventCount = freerdp_get_event_handles(session->instance->context, eventHandles, 64);
        if (eventCount > 0)
        {
            for (DWORD i = 0; i < eventCount; i++)
            {
                if (WaitForSingleObject(eventHandles[i], 0) == WAIT_OBJECT_0)
                {
                    freerdp_check_event_handles(session->instance->context);
                }
            }
        }
        UINT32 events_ms = (UINT32)(GetTickCount64() - phase_start);

        if (freerdp_shall_disconnect_context(session->instance->context))
            break;

        phase_start = GetTickCount64();
        if (!process_pending_resize(session))
            break;
        UINT32 resize_ms = (UINT32)(GetTickCount64() - phase_start);

        log_loop_stats_if_due(session,
                              (UINT32)(GetTickCount64() - loop_start),
                              input_ms,
                              clipboard_ms,
                              check_fds_ms,
                              events_ms,
                              resize_ms);

        Sleep(2);
    }


    shutdown_instance(session);
    session->running = false;
    emit_status(session, 3, NULL);

    return 0;
}

rdp_session* rdp_session_connect(const char* host, const char* connect_host, const char* domain, const char* user, const char* password,
                                 const char* gateway_host, const char* gateway_domain, const char* gateway_user, const char* gateway_password,
                                 int width, int height, int color_depth, bool compression, bool font_smoothing, bool bitmap_cache,
                                 bool desktop_wallpaper, bool themes, bool menu_animations, bool full_window_drag, int connection_type,
                                 uint32_t keyboard_layout,
                                 FrameCallback frame_callback, ClipboardTextCallback clipboard_callback, StatusCallback status_callback, CertificateDecisionCallback certificate_decision_callback) {
    rdp_session* session = calloc(1, sizeof(rdp_session));
    if (!session) return NULL;

    session->callback = frame_callback;
    session->clipboard_text_callback = clipboard_callback;
    session->status_callback = status_callback;
    session->certificate_decision_callback = certificate_decision_callback;
    session->render_mode = get_configured_rendering_mode();
    InitializeCriticalSection(&session->resize_lock);
    InitializeCriticalSection(&session->input_lock);
    InitializeCriticalSection(&session->clipboard_lock);

    UINT32 initial_width = (UINT32)width;
    UINT32 initial_height = (UINT32)height;
    normalize_resolution(&initial_width, &initial_height);
    session->target_width = initial_width;
    session->target_height = initial_height;

    connection_params* params = malloc(sizeof(connection_params));
    if (!params)
    {
        rdp_session_free(session);
        return NULL;
    }
    memset(params, 0, sizeof(connection_params));
    params->session = session;
    strncpy(params->host, host, 255);
    strncpy(params->connect_host, connect_host && connect_host[0] != '\0' ? connect_host : host, 255);
    strncpy(params->domain, domain, 255);
    strncpy(params->user, user, 255);
    strncpy(params->password, password, 255);
    if (gateway_host) strncpy(params->gateway_host, gateway_host, 255);
    if (gateway_domain) strncpy(params->gateway_domain, gateway_domain, 255);
    if (gateway_user) strncpy(params->gateway_user, gateway_user, 255);
    if (gateway_password) strncpy(params->gateway_password, gateway_password, 255);
    params->width = (int)initial_width;
    params->height = (int)initial_height;
    params->color_depth = (int)normalize_color_depth(color_depth);
    params->compression = compression;
    params->font_smoothing = font_smoothing;
    params->bitmap_cache = bitmap_cache;
    params->desktop_wallpaper = desktop_wallpaper;
    params->themes = themes;
    params->menu_animations = menu_animations;
    params->full_window_drag = full_window_drag;
    params->connection_type = (int)normalize_connection_type(connection_type);
    params->keyboard_layout = keyboard_layout;

    session->running = true;
    session->thread = CreateThread(NULL, 0, rdp_thread_func, params, 0, NULL);

    if (!session->thread) {
        free(params);
        session->running = false;
        rdp_session_free(session);
        return NULL;
    }

    return session;
}

void rdp_session_disconnect(rdp_session* session) {
    if (!session) return;
    session->running = false;

    if (session->instance && session->instance->context)
    {
        freerdp_abort_connect_context(session->instance->context);
    }

    if (session->thread) {
        WaitForSingleObject(session->thread, INFINITE);
        CloseHandle(session->thread);
        session->thread = NULL;
    }
}

void rdp_session_free(rdp_session* session) {
    if (!session) return;
    rdp_session_disconnect(session);
    session->callback = NULL;
    session->clipboard_text_callback = NULL;
    session->status_callback = NULL;
    DeleteCriticalSection(&session->resize_lock);
    DeleteCriticalSection(&session->input_lock);
    DeleteCriticalSection(&session->clipboard_lock);
    free_local_clipboard_text(session);
    free(session);
}

void rdp_session_update_resolution(rdp_session* session, int width, int height) {
    if (!session || width <= 0 || height <= 0) return;
    queue_resolution_update(session, (UINT32)width, (UINT32)height);
}
