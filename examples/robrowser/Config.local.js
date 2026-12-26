// NeolithSharp 對接 roBrowserLegacy 的免設定範本（2026-12-26 查證形狀）
// 用法：把這個檔案複製到 roBrowserLegacy 專案根目錄（與 Config.js
// 同層；新版兩檔制：Config.js 預設 + Config.local.js 本地覆寫，
// 本檔即覆寫層，更新 roBrowser 不會被蓋掉），其他不用改。
// 前提：NeolithSharp server 跑在同一台機器（127.0.0.1），
// 以 NEOLITH_PROTOCOL=ro NEOLITH_PACKETVER=20211103 啟動，
// 不要設 NEOLITH_PACKET_KEYS（roBrowser 不支援 packet_obfuscation）。
// server 在別台（例如手機開服、電腦開瀏覽器）時，把下面三處
// 127.0.0.1 換成 server 的區網 IP，並在 server 端設
// NEOLITH_PUBLIC_IP=<同一個 IP>。
window.ROConfigLocal = {
	servers: [
		{
			display: 'NeolithSharp',
			desc: 'NeolithSharp 本機伺服器',
			address: '127.0.0.1',
			port: 16900,
			packetver: 20211103,
			renewal: true,
			packetKeys: false,
			socketProxy: 'ws://127.0.0.1:5999/',
			adminList: [2000000]
		}
	],
	// 本地 GRF 模式：保留 Intro 畫面，把 GRF 等檔案拖進去即可，
	// 不必架 Remote Client。改用 Remote Client 時設 true 並填
	// servers[0].remoteClient。
	skipIntro: false,
	skipServerList: true,
	// 對接除錯用：瀏覽器主控台看封包與錯誤（F12）。
	enableConsole: true,
	packetDump: false,
	// server 回覆 char/map 位址若與 address 不同，強制用 address，
	// 避免 wsProxy 目標路徑對不上白名單。
	forceUseAddress: true
};
