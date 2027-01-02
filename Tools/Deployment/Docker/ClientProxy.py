"""Development-only TCP forwarding; TLS remains end-to-end."""
import asyncio

async def pipe(reader, writer):
    while data := await reader.read(65536):
        writer.write(data)
        await writer.drain()
    if writer.can_write_eof():
        writer.write_eof()

async def forward(reader, writer, port):
    upstream = None
    try:
        remote, upstream = await asyncio.wait_for(asyncio.open_connection('127.0.0.1', port), 5)
        tasks = [asyncio.create_task(pipe(reader, upstream)), asyncio.create_task(pipe(remote, writer))]
        try:
            await asyncio.gather(*tasks)
        finally:
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)
    except (OSError, asyncio.TimeoutError):
        pass
    finally:
        writer.close()
        if upstream:
            upstream.close()

async def main():
    servers = []
    for public, target in ((17443, 7443), (17000, 7000)):
        servers.append(await asyncio.start_server(lambda r,w,p=target: forward(r,w,p), '0.0.0.0', public, limit=65536))
    await asyncio.gather(*(s.serve_forever() for s in servers))

if __name__ == '__main__':
    asyncio.run(main())
