#include "ext-idle-notify-v1-client-protocol.h"

#include <errno.h>
#include <poll.h>
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <wayland-client.h>

typedef void (*idle_callback_t)(int is_idle);

typedef struct idle_wayland_ctx {
    struct wl_display *display;
    struct wl_registry *registry;
    struct wl_seat *seat;
    struct ext_idle_notifier_v1 *notifier;
    struct ext_idle_notification_v1 *notification;
    uint32_t notifier_version;
    idle_callback_t callback;
    volatile int stop_requested;
} idle_wayland_ctx_t;

static void on_idled(void *data, struct ext_idle_notification_v1 *notification) {
    (void)notification;
    idle_wayland_ctx_t *ctx = (idle_wayland_ctx_t *)data;
    if (ctx != NULL && ctx->callback != NULL &&
        __atomic_load_n(&ctx->stop_requested, __ATOMIC_ACQUIRE) == 0) {
        ctx->callback(1);
    }
}

static void on_resumed(void *data, struct ext_idle_notification_v1 *notification) {
    (void)notification;
    idle_wayland_ctx_t *ctx = (idle_wayland_ctx_t *)data;
    if (ctx != NULL && ctx->callback != NULL &&
        __atomic_load_n(&ctx->stop_requested, __ATOMIC_ACQUIRE) == 0) {
        ctx->callback(0);
    }
}

static const struct ext_idle_notification_v1_listener notification_listener = {
    .idled = on_idled,
    .resumed = on_resumed,
};

static void on_registry_global(
    void *data,
    struct wl_registry *registry,
    uint32_t name,
    const char *interface,
    uint32_t version) {
    idle_wayland_ctx_t *ctx = (idle_wayland_ctx_t *)data;

    if (strcmp(interface, wl_seat_interface.name) == 0 && ctx->seat == NULL) {
        ctx->seat = wl_registry_bind(registry, name, &wl_seat_interface, 1);
    } else if (strcmp(interface, ext_idle_notifier_v1_interface.name) == 0 &&
               ctx->notifier == NULL) {
        uint32_t bind_version = version >= 2 ? 2 : 1;
        ctx->notifier_version = bind_version;
        ctx->notifier = wl_registry_bind(
            registry, name, &ext_idle_notifier_v1_interface, bind_version);
    }
}

static void on_registry_global_remove(
    void *data,
    struct wl_registry *registry,
    uint32_t name) {
    (void)data;
    (void)registry;
    (void)name;
}

static const struct wl_registry_listener registry_listener = {
    .global = on_registry_global,
    .global_remove = on_registry_global_remove,
};

void idle_wayland_destroy(void *handle);

void *idle_wayland_create(uint32_t timeout_ms, idle_callback_t callback) {
    if (callback == NULL) {
        return NULL;
    }

    idle_wayland_ctx_t *ctx = calloc(1, sizeof(idle_wayland_ctx_t));
    if (ctx == NULL) {
        return NULL;
    }

    ctx->callback = callback;
    ctx->display = wl_display_connect(NULL);
    if (ctx->display == NULL) {
        free(ctx);
        return NULL;
    }

    ctx->registry = wl_display_get_registry(ctx->display);
    if (ctx->registry == NULL) {
        idle_wayland_destroy(ctx);
        return NULL;
    }

    wl_registry_add_listener(ctx->registry, &registry_listener, ctx);
    if (wl_display_roundtrip(ctx->display) < 0) {
        idle_wayland_destroy(ctx);
        return NULL;
    }

    if (ctx->seat == NULL || ctx->notifier == NULL) {
        idle_wayland_destroy(ctx);
        return NULL;
    }

    if (ctx->notifier_version >= 2) {
        ctx->notification = ext_idle_notifier_v1_get_input_idle_notification(
            ctx->notifier, timeout_ms, ctx->seat);
    } else {
        ctx->notification = ext_idle_notifier_v1_get_idle_notification(
            ctx->notifier, timeout_ms, ctx->seat);
    }

    if (ctx->notification == NULL) {
        idle_wayland_destroy(ctx);
        return NULL;
    }

    ext_idle_notification_v1_add_listener(
        ctx->notification, &notification_listener, ctx);

    if (wl_display_flush(ctx->display) < 0 && errno != EAGAIN) {
        idle_wayland_destroy(ctx);
        return NULL;
    }

    return ctx;
}

int idle_wayland_dispatch(void *handle, int poll_timeout_ms) {
    idle_wayland_ctx_t *ctx = (idle_wayland_ctx_t *)handle;
    if (ctx == NULL || ctx->display == NULL) {
        return -1;
    }

    if (__atomic_load_n(&ctx->stop_requested, __ATOMIC_ACQUIRE) != 0) {
        return 1;
    }

    while (wl_display_prepare_read(ctx->display) != 0) {
        if (wl_display_dispatch_pending(ctx->display) < 0) {
            return -1;
        }
        if (__atomic_load_n(&ctx->stop_requested, __ATOMIC_ACQUIRE) != 0) {
            return 1;
        }
    }

    while (wl_display_flush(ctx->display) < 0) {
        if (errno == EAGAIN) {
            struct pollfd pfd_out = {
                .fd = wl_display_get_fd(ctx->display),
                .events = POLLOUT,
                .revents = 0
            };
            int out_ret = poll(&pfd_out, 1, poll_timeout_ms);
            if (out_ret <= 0) {
                break;
            }
        } else {
            wl_display_cancel_read(ctx->display);
            return -1;
        }
    }

    struct pollfd pfd = {
        .fd = wl_display_get_fd(ctx->display),
        .events = POLLIN,
        .revents = 0
    };

    int ret = poll(&pfd, 1, poll_timeout_ms);
    if (ret > 0 && (pfd.revents & POLLIN)) {
        if (wl_display_read_events(ctx->display) < 0) {
            return -1;
        }
        if (wl_display_dispatch_pending(ctx->display) < 0) {
            return -1;
        }
    } else {
        wl_display_cancel_read(ctx->display);
        if (ret < 0 && errno != EINTR) {
            return -1;
        }
    }

    if (pfd.revents & (POLLERR | POLLHUP)) {
        return -1;
    }

    return __atomic_load_n(&ctx->stop_requested, __ATOMIC_ACQUIRE) != 0 ? 1 : 0;
}

void idle_wayland_stop(void *handle) {
    idle_wayland_ctx_t *ctx = (idle_wayland_ctx_t *)handle;
    if (ctx != NULL) {
        __atomic_store_n(&ctx->stop_requested, 1, __ATOMIC_RELEASE);
    }
}

void idle_wayland_destroy(void *handle) {
    idle_wayland_ctx_t *ctx = (idle_wayland_ctx_t *)handle;
    if (ctx == NULL) {
        return;
    }

    if (ctx->notification != NULL) {
        ext_idle_notification_v1_destroy(ctx->notification);
        ctx->notification = NULL;
    }
    if (ctx->notifier != NULL) {
        ext_idle_notifier_v1_destroy(ctx->notifier);
        ctx->notifier = NULL;
    }
    if (ctx->seat != NULL) {
        wl_seat_destroy(ctx->seat);
        ctx->seat = NULL;
    }
    if (ctx->registry != NULL) {
        wl_registry_destroy(ctx->registry);
        ctx->registry = NULL;
    }
    if (ctx->display != NULL) {
        wl_display_flush(ctx->display);
        wl_display_disconnect(ctx->display);
        ctx->display = NULL;
    }

    free(ctx);
}
