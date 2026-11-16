#include "tqsdk/ipc/tls_options.h"

namespace tqsdk {

ipc::TlsOptions make_ipc_tls_options(const IpcConfig& ipc, bool gateway) {
    ipc::TlsOptions options;
    options.ca_file             = ipc.tls.ca_file;
    options.server_name         = ipc.tls.server_name;
    options.min_version         = ipc.tls.min_version;
    options.verify_peer         = ipc.tls.verify_peer;
    options.require_client_cert = ipc.tls.require_client_cert;
    options.handshake_timeout   = ipc.handshake_timeout;
    const auto& identity        = gateway ? ipc.tls.gateway : ipc.tls.node;
    options.cert_file           = identity.cert_file;
    options.key_file            = identity.key_file;
    return options;
}

} // namespace tqsdk
