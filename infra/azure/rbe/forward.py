"""Expose only the forwarded NativeLink sockets inside a networkless worker."""

import asyncio


async def pump(reader, writer):
    while data := await reader.read(262144):
        writer.write(data)
        await writer.drain()
    writer.write_eof()


async def forward(reader, writer):
    port = writer.get_extra_info("sockname")[1]
    try:
        upstream, downstream = await asyncio.open_unix_connection(f"/links/{port}")
        try:
            await asyncio.gather(pump(reader, downstream), pump(upstream, writer))
        finally:
            downstream.close()
    finally:
        writer.close()


async def main():
    servers = [await asyncio.start_server(forward, "127.0.0.1", port) for port in (50051, 50061)]
    await asyncio.gather(*(server.serve_forever() for server in servers))


asyncio.run(main())
