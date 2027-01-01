# The outer verifier guards worker uploads. The filesystem verifier also
# checks fills from central storage, which bypass the outer upload path.
def verified: {verify: {verify_size: true, verify_hash: true, backend: .}};

def disk: {
    filesystem: {
        content_path: ($root + "/cas"),
        temp_path: ($root + "/tmp"),
        eviction_policy: {max_bytes: $max_bytes}
    }
};

def central: {
    grpc: {
        instance_name: "",
        store_type: "cas",
        endpoints: [{address: $upstream}],
        experimental_remote_cache_compression: $zstd
    }
};

{
    stores: [({fast_slow: {fast: (disk | verified), slow: central}} | verified) + {name: "cas"}],
    servers: [{
        name: "host-cas",
        listener: {http: {socket_address: $listen}},
        services: {
            cas: [{cas_store: "cas"}],
            bytestream: [{cas_store: "cas"}],
            capabilities: [{}],
            health: {}
        }
    }]
}
