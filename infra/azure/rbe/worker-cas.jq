# NativeLink 1.9 verifies hashes on writes. Stream each download through a
# non-storing verified fill before the worker can use the private disk copy.
.stores[1].fast_slow.slow |= (
    .grpc.endpoints = [{address: $endpoint}] |
    {fast_slow: {
        fast_direction: "get",
        fast: {verify: {verify_size: true, verify_hash: true, backend: {noop: {}}}},
        slow: .
    }}
)
