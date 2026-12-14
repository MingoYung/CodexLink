(function (command, exit, oldPort) {
  "use strict";
  const panel = "/usercenter/user/mysinglenode.html";
  const reply = (state, port = 0, minutes = 0) => ({ state, port, minutes });
  if (location.origin !== "https://my.vip16888.com") return reply("unavailable");
  if (location.pathname === "/signin.html" || document.querySelector("#loginPassword"))
    return reply("login");
  if (location.pathname !== panel) return reply("loading");

  const text = el => (el ? el.textContent.trim().replace(/\s+/g, " ") : "");
  const shown = el => el && !el.disabled && el.getClientRects().length !== 0 &&
    getComputedStyle(el).visibility === "visible";
  const portOf = el => {
    const value = text(el);
    if (!/^[0-9]{1,5}$/.test(value)) return 0;
    const port = Number(value);
    return port >= 1 && port <= 65535 ? port : 0;
  };
  const activeModal = () => Array.from(document.querySelectorAll(".sn-modal")).filter(shown);
  const titleOf = modal => text(modal.querySelector(".sn-modal__head h4"));

  if (command === "receipt") {
    const modals = activeModal();
    if (modals.length !== 1) return reply("loading");
    const modal = modals[0];
    const heading = text(modal.querySelector(".sn-portok__title"));
    const minuteText = text(modal.querySelector(".sn-portok__min"));
    const minuteMatch = /^(\d{1,2})\s*分钟后$/.exec(minuteText);
    if (titleOf(modal) !== "端口更换成功" ||
        heading !== "【" + exit + "】已更换新的端口" ||
        !minuteMatch || Number(minuteMatch[1]) < 1 || Number(minuteMatch[1]) > 60)
      return reply("loading");
    return reply("accepted", 0, Number(minuteMatch[1]));
  }

  if (command === "send" || command === "confirm") {
    const modals = activeModal();
    if (modals.length !== 1) return reply("unavailable");
    const modal = modals[0];
    const ok = modal.querySelectorAll(".sn-cf__ok");
    if (titleOf(modal) !== "更换端口" ||
        text(modal.querySelector(".sn-cf__title .sn-mono")) !== exit ||
        portOf(modal.querySelector(".sn-cf__desc .sn-port__num")) !== oldPort ||
        ok.length !== 1 || text(ok[0]) !== "确定更换" || !shown(ok[0]))
      return reply("unavailable");
    if (command === "send") ok[0].click();
    return reply(command === "send" ? "sent" : "confirmed");
  }

  const ipMarkers = Array.from(document.querySelectorAll(".sn-ip__main > span:first-child"))
    .filter(el => shown(el) && text(el) === exit);
  if (ipMarkers.length !== 1) return reply(ipMarkers.length ? "ambiguous" : "loading");
  let row = ipMarkers[0].parentElement;
  while (row && row !== document.body && !row.querySelector(".sn-port__num[data-sn-port]"))
    row = row.parentElement;
  if (!row || row === document.body || row.querySelectorAll(".sn-ip__main").length !== 1)
    return reply("unavailable");
  const ports = row.querySelectorAll(".sn-port__num[data-sn-port]");
  const port = ports.length === 1 && shown(ports[0]) ? portOf(ports[0]) : 0;
  if (!port) return reply("unavailable");
  if (/已过期/.test(text(row))) return reply("expired", port);
  if (command === "inspect") return reply("ready", port);
  if (command !== "open" || port !== oldPort || activeModal().length !== 0)
    return reply("unavailable");
  const button = Array.from(ports[0].parentElement.querySelectorAll(".sn-link"))
    .filter(el => shown(el) && text(el) === "更换");
  if (button.length !== 1) return reply("unavailable");
  button[0].click();
  return reply("opened");
})
