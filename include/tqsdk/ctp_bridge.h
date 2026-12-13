#pragma once

#ifdef __cplusplus
extern "C" {
#endif

typedef struct TqCtpBridge TqCtpBridge;
typedef void (*TqCtpEventCallback)(void* user, const char* event_json);

int tq_ctp_abi_version(void);

TqCtpBridge* tq_ctp_create(const char* config_json);
void tq_ctp_destroy(TqCtpBridge* bridge);
int tq_ctp_start(TqCtpBridge* bridge);
void tq_ctp_stop(TqCtpBridge* bridge);
void tq_ctp_set_callback(TqCtpBridge* bridge, TqCtpEventCallback callback, void* user);

int tq_ctp_subscribe_quotes(TqCtpBridge* bridge, const char* symbols_json);
int tq_ctp_release_quotes(TqCtpBridge* bridge, const char* symbols_json);
int tq_ctp_insert_order(TqCtpBridge* bridge, const char* request_json);
int tq_ctp_cancel_order(TqCtpBridge* bridge, const char* request_json);
int tq_ctp_request_snapshot(TqCtpBridge* bridge);
int tq_ctp_request_service(TqCtpBridge* bridge, const char* request_json);

#ifdef __cplusplus
}
#endif
