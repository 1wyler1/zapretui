# AppRouter — third-party notices

## ProxyBridge for Windows

Adapted from [InterceptSuite/ProxyBridge, commit 27e192086903b92b625e23b82b52b3791b26968a](https://github.com/InterceptSuite/ProxyBridge/tree/27e192086903b92b625e23b82b52b3791b26968a/Windows/src).

Copyright (c) 2025 Anof-cyber/InterceptSuite. Distributed under the [MIT license](LICENSE.ProxyBridge). Include the full notice and license with distributions of this component.

`pb_relay.c` contains the adapted IOCP worker pool from upstream. The Windows TCP reflection and SOCKS5 mechanisms follow the upstream design. The ZapretUI helper uses a fixed local endpoint, exact per-user executable selection, a constrained binary protocol, separate UDP forwarding, and no UI, update feed, configurable proxies, rule files, firewall modification, DNS inspection or traffic logging.

## WinDivert

The helper links dynamically to the WinDivert 2.2.2 library shipped with ZapretUI. The source, binary and LGPL-3.0 distribution details are in [the project notices](../THIRD_PARTY_NOTICES.md). No additional driver binaries are bundled by this component.
