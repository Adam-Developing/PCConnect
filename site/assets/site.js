/* ==========================================================================
   PCConnect v2 - Shared Website Runtime and API Client
   Zero third-party framework dependencies; strict DOM text escaping.
   ========================================================================== */
(function () {
  "use strict";

  const SESSION_KEY = "pcconnect_web_session_v2";
  const CONSENT_KEY = "pcconnect_cookie_consent_v2";
  const CLARITY_ID = "k8hz573har";
  const CLIENT_VERSION = "2.0.0-web";
  const SITE_BASE = /^\/staging(?=\/|$)/i.test(window.location.pathname) ? "/staging" : "";

  function siteHref(path) {
    if (!path || path === "/") {
      return SITE_BASE ? SITE_BASE + "/" : "/";
    }
    return SITE_BASE + path;
  }

  // ── Session Storage (tab-scoped for security) ────────────────────────────

  function loadSession() {
    try {
      const raw = sessionStorage.getItem(SESSION_KEY);
      return raw ? JSON.parse(raw) : null;
    } catch {
      return null;
    }
  }

  function saveSession(tokens) {
    if (!tokens || !tokens.accessToken || !tokens.refreshToken) return;
    sessionStorage.setItem(
      SESSION_KEY,
      JSON.stringify({
        accessToken: tokens.accessToken,
        refreshToken: tokens.refreshToken,
        user: tokens.user || null,
      })
    );
  }

  function clearSession() {
    sessionStorage.removeItem(SESSION_KEY);
  }

  // ── v2 API Client ────────────────────────────────────────────────────────

  async function apiRequest(method, path, body, options = {}) {
    const session = loadSession();
    const headers = { Accept: "application/json" };

    if (body !== undefined && body !== null) {
      headers["Content-Type"] = "application/json";
    }
    if (options.auth && session && session.accessToken) {
      headers["Authorization"] = "Bearer " + session.accessToken;
    }

    let response = await fetch(path, {
      method,
      headers,
      body: body !== undefined && body !== null ? JSON.stringify(body) : undefined,
    });

    // Automatic single token refresh on expired access token
    if (
      response.status === 401 &&
      options.auth &&
      !options._retried &&
      session &&
      session.refreshToken
    ) {
      const cloned = response.clone();
      let errCode = "";
      try {
        const errPayload = await cloned.json();
        errCode = (errPayload && errPayload.error && errPayload.error.code) || "";
      } catch {
        // Ignore parse error
      }

      if (errCode === "auth.token_expired" || errCode === "auth.token_invalid") {
        const refreshed = await tryRefreshSession(session.refreshToken);
        if (refreshed) {
          return apiRequest(method, path, body, { ...options, _retried: true });
        }
        clearSession();
      }
    }

    if (response.status === 204) {
      return null;
    }

    let payload = null;
    const contentType = response.headers.get("content-type") || "";
    if (contentType.includes("application/json")) {
      try {
        payload = await response.json();
      } catch {
        payload = null;
      }
    }

    if (!response.ok) {
      const message =
        (payload && payload.error && payload.error.message) ||
        "Request failed (" + response.status + "). Please try again.";
      const code = (payload && payload.error && payload.error.code) || "http." + response.status;
      const err = new Error(message);
      err.code = code;
      err.status = response.status;
      throw err;
    }

    return payload;
  }

  async function tryRefreshSession(refreshToken) {
    try {
      const res = await fetch("/v2/auth/refresh", {
        method: "POST",
        headers: { "Content-Type": "application/json", Accept: "application/json" },
        body: JSON.stringify({ refreshToken }),
      });
      if (!res.ok) return false;
      const tokens = await res.json();
      saveSession(tokens);
      return true;
    } catch {
      return false;
    }
  }

  // ── Navigation & Footer ──────────────────────────────────────────────────

  function normalizePath(p) {
    if (!p) return "/";
    let clean = p;
    if (SITE_BASE && clean.toLowerCase().startsWith(SITE_BASE)) {
      clean = clean.slice(SITE_BASE.length) || "/";
    }
    if (clean === "/" || clean === "/index.html") return "/";
    return clean.replace(/\.html$/i, "").replace(/\/+$/, "");
  }

  function renderHeader() {
    const mount = document.getElementById("site-header");
    if (!mount) return;

    const current = normalizePath(window.location.pathname);
    const session = loadSession();

    const navItems = [
      { href: "/", label: "Home" },
      { href: "/download", label: "Download" },
      { href: "/how-to-install", label: "How to Install" },
      { href: "/screenshots", label: "Screenshots" },
      { href: "/about", label: "About" },
      { href: "/feedback", label: "Feedback" },
      { href: "/contact", label: "Contact" },
    ];

    const linksHtml = navItems
      .map((item) => {
        const active = current === item.href ? ' class="active"' : "";
        return `<li><a href="${siteHref(item.href)}"${active}>${item.label}</a></li>`;
      })
      .join("");

    const actionsHtml = session
      ? `<a href="${siteHref("/account")}" class="btn btn-primary btn-sm">My Account</a>`
      : `<a href="${siteHref("/account")}" class="btn btn-nav-ghost btn-sm">Sign In</a>
         <a href="${siteHref("/sign-up")}" class="btn btn-primary btn-sm">Get Started</a>`;

    mount.innerHTML = `
      <div class="container nav-bar">
        <a href="${siteHref("/")}" class="brand-link">
          <img src="${siteHref("/assets/logo.png")}" alt="PCConnect logo" class="brand-logo" onerror="this.style.display='none'" />
          <span>PCConnect</span>
        </a>
        <button type="button" class="nav-toggle" id="nav-toggle-btn" aria-expanded="false" aria-controls="nav-collapse-menu" aria-label="Toggle navigation">
          <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><line x1="3" y1="6" x2="21" y2="6"/><line x1="3" y1="12" x2="21" y2="12"/><line x1="3" y1="18" x2="21" y2="18"/></svg>
        </button>
        <nav class="nav-collapse" id="nav-collapse-menu" aria-label="Main navigation">
          <ul class="nav-links">${linksHtml}</ul>
          <div class="nav-actions">${actionsHtml}</div>
        </nav>
      </div>
    `;

    const toggleBtn = document.getElementById("nav-toggle-btn");
    const menu = document.getElementById("nav-collapse-menu");
    if (toggleBtn && menu) {
      toggleBtn.addEventListener("click", function () {
        const isOpen = menu.classList.toggle("open");
        toggleBtn.setAttribute("aria-expanded", isOpen ? "true" : "false");
      });
    }
  }

  function renderFooter() {
    const mount = document.getElementById("site-footer");
    if (!mount) return;

    const year = new Date().getFullYear();
    mount.innerHTML = `
      <div class="container">
        <div class="footer-grid">
          <div>
            <h4>PCConnect</h4>
            <p>Control your computer from your phone and schedule full-screen reminders across every PC you own.</p>
          </div>
          <div>
            <h4>Product</h4>
            <ul class="footer-links">
              <li><a href="${siteHref("/download")}">Download</a></li>
              <li><a href="${siteHref("/how-to-install")}">How to Install</a></li>
              <li><a href="${siteHref("/screenshots")}">Screenshots</a></li>
              <li><a href="${siteHref("/about")}">About PCConnect</a></li>
            </ul>
          </div>
          <div>
            <h4>Account &amp; Support</h4>
            <ul class="footer-links">
              <li><a href="${siteHref("/sign-up")}">Create Account</a></li>
              <li><a href="${siteHref("/account")}">Manage Account</a></li>
              <li><a href="${siteHref("/password-reset")}">Reset Password</a></li>
              <li><a href="${siteHref("/feedback")}">Send Feedback</a></li>
              <li><a href="${siteHref("/contact")}">Contact Support</a></li>
            </ul>
          </div>
          <div>
            <h4>Legal &amp; Contact</h4>
            <ul class="footer-links">
              <li><a href="mailto:pcconnect@adamdeveloping.co.uk">pcconnect@adamdeveloping.co.uk</a></li>
              <li><a href="${siteHref("/privacy")}">Privacy Policy</a></li>
              <li><a href="${siteHref("/google-play-privacy")}">Google Play Privacy</a></li>
              <li><a href="${siteHref("/terms-conditions")}">Terms &amp; Conditions</a></li>
              <li><a href="${siteHref("/unsubscribe")}">Email Preferences</a></li>
            </ul>
          </div>
        </div>
        <div class="footer-bottom">
          <span>&copy; ${year} PCConnect. Built by <a href="https://adamdeveloping.co.uk" target="_blank" rel="noopener">Adam Developing</a>.</span>
        </div>
      </div>
    `;
  }

  // ── Cookie Consent & Analytics (Opt-In Only) ─────────────────────────────

  function loadClarity() {
    if (window.__pcconnectClarityLoaded) return;
    window.__pcconnectClarityLoaded = true;
    (function (c, l, a, r, i, t, y) {
      c[a] =
        c[a] ||
        function () {
          (c[a].q = c[a].q || []).push(arguments);
        };
      t = l.createElement(r);
      t.async = 1;
      t.src = "https://www.clarity.ms/tag/" + i;
      y = l.getElementsByTagName(r)[0];
      y.parentNode.insertBefore(t, y);
    })(window, document, "clarity", "script", CLARITY_ID);
  }

  function initCookieConsent() {
    let choice = null;
    try {
      choice = localStorage.getItem(CONSENT_KEY);
    } catch {
      return;
    }

    if (choice === "accepted") {
      loadClarity();
      return;
    }
    if (choice === "declined") {
      return;
    }

    const banner = document.createElement("aside");
    banner.className = "cookie-banner";
    banner.setAttribute("role", "region");
    banner.setAttribute("aria-label", "Cookie preferences");
    banner.innerHTML = `
      <p>We use optional analytics cookies (Microsoft Clarity) to understand how the website is used and improve reliability. Essential functionality works without analytics. <a href="${siteHref("/privacy")}">Privacy Policy</a>.</p>
      <div class="cookie-actions">
        <button type="button" class="btn btn-hero-secondary btn-sm" id="cookie-decline">Essential Only</button>
        <button type="button" class="btn btn-primary btn-sm" id="cookie-accept">Accept Analytics</button>
      </div>
    `;
    document.body.appendChild(banner);

    document.getElementById("cookie-decline").addEventListener("click", function () {
      try {
        localStorage.setItem(CONSENT_KEY, "declined");
      } catch {}
      banner.remove();
    });

    document.getElementById("cookie-accept").addEventListener("click", function () {
      try {
        localStorage.setItem(CONSENT_KEY, "accepted");
      } catch {}
      loadClarity();
      banner.remove();
    });
  }

  // ── UI Helpers ───────────────────────────────────────────────────────────

  function showAlert(el, type, text) {
    if (!el) return;
    el.className = "alert alert-" + type;
    el.textContent = text;
    el.classList.remove("hidden");
  }

  function hideAlert(el) {
    if (!el) return;
    el.classList.add("hidden");
    el.textContent = "";
  }

  function detectTimezone() {
    try {
      return Intl.DateTimeFormat().resolvedOptions().timeZone || "Europe/London";
    } catch {
      return "Europe/London";
    }
  }

  function checkPasswordClientPolicy(password, username, email) {
    if (!password || password.length < 12) {
      return "Password must be at least 12 characters long.";
    }
    if (password.length > 256) {
      return "Password must be at most 256 characters long.";
    }
    if (/^(.)\1+$/.test(password)) {
      return "Password must not be a single repeated character.";
    }
    const lower = password.toLowerCase();
    if (username && username.trim().length >= 4 && lower.includes(username.trim().toLowerCase())) {
      return "Password must not contain your username.";
    }
    if (email && email.trim().length >= 4 && lower.includes(email.trim().toLowerCase())) {
      return "Password must not contain your email address.";
    }
    return null;
  }

  // ── Page Controllers ─────────────────────────────────────────────────────

  function initSignupPage() {
    const form = document.getElementById("signup-form");
    if (!form) return;

    const alertBox = document.getElementById("signup-alert");
    const submitBtn = document.getElementById("signup-submit");
    const tzField = document.getElementById("detected-tz");
    if (tzField) tzField.textContent = detectTimezone();

    form.addEventListener("submit", async function (e) {
      e.preventDefault();
      hideAlert(alertBox);

      const displayName = document.getElementById("displayName").value.trim();
      const username = document.getElementById("username").value.trim();
      const email = document.getElementById("email").value.trim();
      const password = document.getElementById("password").value;
      const confirmPassword = document.getElementById("confirmPassword").value;
      const acceptTerms = document.getElementById("acceptTerms").checked;
      const marketingOptIn = document.getElementById("marketingOptIn").checked;

      if (username.length < 3 || username.length > 64) {
        showAlert(alertBox, "error", "Username must be between 3 and 64 characters.");
        return;
      }
      if (password !== confirmPassword) {
        showAlert(alertBox, "error", "Passwords do not match.");
        return;
      }
      const policyError = checkPasswordClientPolicy(password, username, email);
      if (policyError) {
        showAlert(alertBox, "error", policyError);
        return;
      }
      if (!acceptTerms) {
        showAlert(alertBox, "error", "Please accept the Terms and Conditions and Privacy Policy.");
        return;
      }

      submitBtn.disabled = true;
      submitBtn.textContent = "Creating account...";

      try {
        const tokens = await apiRequest("POST", "/v2/auth/register", {
          username,
          email,
          password,
          displayName: displayName || username,
          timezone: detectTimezone(),
          marketingOptIn,
        });
        saveSession(tokens);
        window.location.href = siteHref("/sign-up-success");
      } catch (err) {
        showAlert(alertBox, "error", err.message);
        submitBtn.disabled = false;
        submitBtn.textContent = "Create Account";
      }
    });
  }

  function initPasswordResetPage() {
    const params = new URLSearchParams(window.location.search);
    const token = (params.get("token") || params.get("code") || "").trim();

    const requestPanel = document.getElementById("reset-request-panel");
    const completePanel = document.getElementById("reset-complete-panel");

    if (token) {
      if (requestPanel) requestPanel.classList.add("hidden");
      if (completePanel) completePanel.classList.remove("hidden");

      const form = document.getElementById("reset-complete-form");
      const alertBox = document.getElementById("reset-complete-alert");
      const submitBtn = document.getElementById("reset-complete-submit");

      if (form) {
        form.addEventListener("submit", async function (e) {
          e.preventDefault();
          hideAlert(alertBox);

          const newPassword = document.getElementById("newPassword").value;
          const confirmPassword = document.getElementById("confirmNewPassword").value;

          if (newPassword !== confirmPassword) {
            showAlert(alertBox, "error", "Passwords do not match.");
            return;
          }
          const policyErr = checkPasswordClientPolicy(newPassword, "", "");
          if (policyErr) {
            showAlert(alertBox, "error", policyErr);
            return;
          }

          submitBtn.disabled = true;
          submitBtn.textContent = "Updating password...";

          try {
            await apiRequest("POST", "/v2/auth/password/reset", {
              token,
              newPassword,
            });
            form.classList.add("hidden");
            showAlert(
              alertBox,
              "success",
              "Your password has been updated and active sessions have been signed out. You can now sign in with your new password."
            );
            const signInLink = document.getElementById("reset-signin-cta");
            if (signInLink) signInLink.classList.remove("hidden");
          } catch (err) {
            showAlert(alertBox, "error", err.message);
            submitBtn.disabled = false;
            submitBtn.textContent = "Set New Password";
          }
        });
      }
      return;
    }

    const reqForm = document.getElementById("reset-request-form");
    const reqAlert = document.getElementById("reset-request-alert");
    const reqBtn = document.getElementById("reset-request-submit");

    if (reqForm) {
      reqForm.addEventListener("submit", async function (e) {
        e.preventDefault();
        hideAlert(reqAlert);

        const email = document.getElementById("resetEmail").value.trim();
        if (!email) {
          showAlert(reqAlert, "error", "Please enter your email address.");
          return;
        }

        reqBtn.disabled = true;
        reqBtn.textContent = "Sending link...";

        try {
          await apiRequest("POST", "/v2/auth/password/forgot", { email });
          showAlert(
            reqAlert,
            "success",
            "If an account exists for that email address, a password reset link has been sent. Please check your inbox and spam folder."
          );
          reqForm.reset();
        } catch (err) {
          showAlert(reqAlert, "error", err.message);
        } finally {
          reqBtn.disabled = false;
          reqBtn.textContent = "Send Reset Link";
        }
      });
    }
  }

  async function initVerifyEmailPage() {
    const statusBox = document.getElementById("verify-alert");
    const actionsBox = document.getElementById("verify-actions");
    if (!statusBox) return;

    const params = new URLSearchParams(window.location.search);
    const token = (params.get("token") || "").trim();

    if (!token) {
      showAlert(
        statusBox,
        "error",
        "No verification token was found in this link. Please open the full link from your verification email."
      );
      return;
    }

    showAlert(statusBox, "info", "Verifying your email address...");

    try {
      await apiRequest("POST", "/v2/auth/email/verify", { token });
      showAlert(statusBox, "success", "Your email address has been verified.");
      if (actionsBox) actionsBox.classList.remove("hidden");
    } catch (err) {
      showAlert(statusBox, "error", err.message);
    }
  }

  function initFeedbackPage() {
    const form = document.getElementById("feedback-form");
    if (!form) return;

    const alertBox = document.getElementById("feedback-alert");
    const submitBtn = document.getElementById("feedback-submit");
    const ratingInput = document.getElementById("rating");
    const starBtns = document.querySelectorAll(".star-btn");

    starBtns.forEach((btn) => {
      btn.addEventListener("click", function () {
        const val = btn.getAttribute("data-rating");
        ratingInput.value = val;
        starBtns.forEach((b) => {
          b.classList.toggle("selected", b.getAttribute("data-rating") === val);
        });
      });
    });

    form.addEventListener("submit", async function (e) {
      e.preventDefault();
      hideAlert(alertBox);

      const name = document.getElementById("name").value.trim();
      const email = document.getElementById("email").value.trim();
      const body = document.getElementById("feedbackBody").value.trim();
      const ratingVal = parseInt(ratingInput.value, 10);

      submitBtn.disabled = true;
      submitBtn.textContent = "Submitting...";

      try {
        await apiRequest(
          "POST",
          "/v2/site/feedback",
          {
            name,
            email,
            body,
            rating: Number.isInteger(ratingVal) ? ratingVal : 5,
          },
          { auth: true }
        );
        showAlert(alertBox, "success", "Thank you for your feedback. Every submission is reviewed directly.");
        form.reset();
        ratingInput.value = "5";
        starBtns.forEach((b) => b.classList.toggle("selected", b.getAttribute("data-rating") === "5"));
      } catch (err) {
        showAlert(alertBox, "error", err.message);
      } finally {
        submitBtn.disabled = false;
        submitBtn.textContent = "Submit Feedback";
      }
    });
  }

  async function initUnsubscribePage() {
    const form = document.getElementById("unsubscribe-form");
    const alertBox = document.getElementById("unsubscribe-alert");
    const submitBtn = document.getElementById("unsubscribe-submit");
    if (!form) return;

    const params = new URLSearchParams(window.location.search);
    const token = (params.get("token") || "").trim();

    if (token) {
      showAlert(alertBox, "info", "Updating your email preferences...");
      try {
        await apiRequest("POST", "/v2/site/unsubscribe", { token });
        showAlert(alertBox, "success", "You have been unsubscribed from PCConnect marketing and announcement emails.");
        form.classList.add("hidden");
        return;
      } catch (err) {
        showAlert(alertBox, "error", err.message);
      }
    }

    form.addEventListener("submit", async function (e) {
      e.preventDefault();
      hideAlert(alertBox);

      const email = document.getElementById("unsubEmail").value.trim();
      if (!email) {
        showAlert(alertBox, "error", "Please enter your email address.");
        return;
      }

      submitBtn.disabled = true;
      submitBtn.textContent = "Updating...";

      try {
        await apiRequest("POST", "/v2/site/unsubscribe", { email });
        showAlert(alertBox, "success", "If that address was subscribed, it has been removed from our mailing list.");
        form.reset();
      } catch (err) {
        showAlert(alertBox, "error", err.message);
      } finally {
        submitBtn.disabled = false;
        submitBtn.textContent = "Unsubscribe";
      }
    });
  }

  function initAccountPage() {
    const loginView = document.getElementById("account-login-view");
    const portalView = document.getElementById("account-portal-view");
    if (!loginView || !portalView) return;

    const loginForm = document.getElementById("account-login-form");
    const loginAlert = document.getElementById("account-login-alert");
    const loginBtn = document.getElementById("account-login-submit");
    const portalAlert = document.getElementById("account-portal-alert");

    async function refreshPortal() {
      const session = loadSession();
      if (!session || !session.accessToken) {
        loginView.classList.remove("hidden");
        portalView.classList.add("hidden");
        renderHeader();
        return;
      }

      try {
        const [profile, devicesPage, sessionsPage] = await Promise.all([
          apiRequest("GET", "/v2/account/profile", null, { auth: true }),
          apiRequest("GET", "/v2/devices", null, { auth: true }),
          apiRequest("GET", "/v2/account/sessions", null, { auth: true }),
        ]);

        loginView.classList.add("hidden");
        portalView.classList.remove("hidden");
        renderHeader();

        document.getElementById("prof-username").textContent = profile.username;
        document.getElementById("prof-email").textContent = profile.email;
        document.getElementById("prof-timezone").textContent = profile.timezone;
        const verifiedBadge = document.getElementById("prof-verified");
        verifiedBadge.textContent = profile.isEmailVerified ? "Verified" : "Unverified";
        verifiedBadge.className = "pill " + (profile.isEmailVerified ? "pill-online" : "pill-warn");

        renderDevices(Array.isArray(devicesPage) ? devicesPage : devicesPage.items || []);
        renderSessions((sessionsPage && sessionsPage.items) || []);
      } catch {
        clearSession();
        loginView.classList.remove("hidden");
        portalView.classList.add("hidden");
        renderHeader();
      }
    }

    function renderDevices(devices) {
      const container = document.getElementById("account-devices-list");
      container.innerHTML = "";
      if (!devices.length) {
        const empty = document.createElement("p");
        empty.style.color = "var(--ink-muted)";
        empty.textContent = "No PCs registered yet. Install PCConnect for Windows and sign in on your PC to add it automatically.";
        container.appendChild(empty);
        return;
      }

      devices.forEach((dev) => {
        const row = document.createElement("div");
        row.className = "data-row";

        const left = document.createElement("div");
        const title = document.createElement("div");
        title.className = "data-row-title";
        title.textContent = dev.displayName + (dev.osVersion ? " (" + dev.osVersion + ")" : "");

        const meta = document.createElement("div");
        meta.className = "data-row-meta";
        meta.textContent = dev.isOnline ? "Online now" : "Offline";

        left.appendChild(title);
        left.appendChild(meta);

        const right = document.createElement("div");
        right.style.display = "flex";
        right.style.alignItems = "center";
        right.style.gap = "10px";

        const pill = document.createElement("span");
        pill.className = "pill " + (dev.isOnline ? "pill-online" : "pill-primary");
        pill.textContent = dev.isOnline ? "Online" : "Offline";

        const revokeBtn = document.createElement("button");
        revokeBtn.type = "button";
        revokeBtn.className = "btn btn-danger btn-sm";
        revokeBtn.textContent = "Remove PC";
        revokeBtn.addEventListener("click", async function () {
          if (!window.confirm("Remove '" + dev.displayName + "' from your account?")) return;
          try {
            await apiRequest("DELETE", "/v2/devices/" + encodeURIComponent(dev.id), null, { auth: true });
            await refreshPortal();
          } catch (err) {
            showAlert(portalAlert, "error", err.message);
          }
        });

        right.appendChild(pill);
        right.appendChild(revokeBtn);
        row.appendChild(left);
        row.appendChild(right);
        container.appendChild(row);
      });
    }

    function formatClientKind(kind) {
      const lower = String(kind || "").toLowerCase();
      if (lower === "mobile" || lower === "android") return "Android phone";
      if (lower === "web") return "Web browser";
      if (lower.includes("desktop")) return "Windows computer";
      return kind || "Device";
    }

    function renderSessions(sessions) {
      const container = document.getElementById("account-sessions-list");
      container.innerHTML = "";

      sessions.forEach((sess) => {
        const row = document.createElement("div");
        row.className = "data-row";

        const left = document.createElement("div");
        const title = document.createElement("div");
        title.className = "data-row-title";
        title.textContent =
          formatClientKind(sess.clientKind) +
          (sess.isCurrent ? " (this browser)" : "");

        const meta = document.createElement("div");
        meta.className = "data-row-meta";
        const issued = new Date(sess.issuedAt).toLocaleDateString("en-GB", {
          day: "numeric",
          month: "short",
          year: "numeric",
        });
        meta.textContent = "Signed in " + issued;

        left.appendChild(title);
        left.appendChild(meta);
        row.appendChild(left);

        if (!sess.isCurrent) {
          const btn = document.createElement("button");
          btn.type = "button";
          btn.className = "btn btn-secondary btn-sm";
          btn.textContent = "Revoke";
          btn.addEventListener("click", async function () {
            try {
              await apiRequest("DELETE", "/v2/account/sessions/" + encodeURIComponent(sess.familyId), null, {
                auth: true,
              });
              await refreshPortal();
            } catch (err) {
              showAlert(portalAlert, "error", err.message);
            }
          });
          row.appendChild(btn);
        } else {
          const badge = document.createElement("span");
          badge.className = "pill pill-online";
          badge.textContent = "Current";
          row.appendChild(badge);
        }

        container.appendChild(row);
      });
    }

    loginForm.addEventListener("submit", async function (e) {
      e.preventDefault();
      hideAlert(loginAlert);

      const login = document.getElementById("loginIdentifier").value.trim();
      const password = document.getElementById("loginPassword").value;

      loginBtn.disabled = true;
      loginBtn.textContent = "Signing in...";

      try {
        const tokens = await apiRequest("POST", "/v2/auth/login", {
          login,
          password,
          clientKind: "web",
          clientVersion: CLIENT_VERSION,
        });
        saveSession(tokens);
        loginForm.reset();
        await refreshPortal();
      } catch (err) {
        showAlert(loginAlert, "error", err.message);
      } finally {
        loginBtn.disabled = false;
        loginBtn.textContent = "Sign In";
      }
    });

    const signOutBtn = document.getElementById("btn-sign-out");
    if (signOutBtn) {
      signOutBtn.addEventListener("click", async function () {
        const sess = loadSession();
        if (sess && sess.refreshToken) {
          try {
            await apiRequest("POST", "/v2/auth/logout", { refreshToken: sess.refreshToken });
          } catch {}
        }
        clearSession();
        await refreshPortal();
      });
    }

    const signOutAllBtn = document.getElementById("btn-sign-out-all");
    if (signOutAllBtn) {
      signOutAllBtn.addEventListener("click", async function () {
        if (!window.confirm("Sign out every phone, PC companion, and browser session on your account?")) return;
        try {
          await apiRequest("POST", "/v2/auth/logout-all", null, { auth: true });
          clearSession();
          await refreshPortal();
        } catch (err) {
          showAlert(portalAlert, "error", err.message);
        }
      });
    }

    const pwForm = document.getElementById("change-password-form");
    if (pwForm) {
      pwForm.addEventListener("submit", async function (e) {
        e.preventDefault();
        hideAlert(portalAlert);

        const currentPassword = document.getElementById("currentPassword").value;
        const newPassword = document.getElementById("accountNewPassword").value;
        const confirmNew = document.getElementById("accountConfirmPassword").value;

        if (newPassword !== confirmNew) {
          showAlert(portalAlert, "error", "New passwords do not match.");
          return;
        }
        const policyErr = checkPasswordClientPolicy(newPassword, "", "");
        if (policyErr) {
          showAlert(portalAlert, "error", policyErr);
          return;
        }

        try {
          await apiRequest(
            "POST",
            "/v2/auth/password/change",
            { currentPassword, newPassword },
            { auth: true }
          );
          clearSession();
          await refreshPortal();
          showAlert(
            loginAlert,
            "success",
            "Password changed and all sessions were signed out. Sign in with your new password."
          );
        } catch (err) {
          showAlert(portalAlert, "error", err.message);
        }
      });
    }

    const exportBtn = document.getElementById("btn-export-data");
    if (exportBtn) {
      exportBtn.addEventListener("click", async function () {
        try {
          const data = await apiRequest("GET", "/v2/account/export", null, { auth: true });
          const blob = new Blob([JSON.stringify(data, null, 2)], { type: "application/json" });
          const url = URL.createObjectURL(blob);
          const a = document.createElement("a");
          a.href = url;
          a.download = "pcconnect-account-export.json";
          document.body.appendChild(a);
          a.click();
          a.remove();
          URL.revokeObjectURL(url);
        } catch (err) {
          showAlert(portalAlert, "error", err.message);
        }
      });
    }

    const deleteBtn = document.getElementById("btn-delete-account");
    if (deleteBtn) {
      deleteBtn.addEventListener("click", async function () {
        const confirmed = window.prompt(
          "This schedules permanent deletion of your PCConnect account, paired PCs, commands, and reminders after 30 days. Type DELETE to confirm:"
        );
        if (confirmed !== "DELETE") return;
        try {
          await apiRequest("DELETE", "/v2/account", null, { auth: true });
          clearSession();
          await refreshPortal();
          showAlert(
            loginAlert,
            "info",
            "Your account has been deactivated and scheduled for permanent erasure in 30 days."
          );
        } catch (err) {
          showAlert(portalAlert, "error", err.message);
        }
      });
    }

    refreshPortal();
  }

  // ── Image & QR Code Lightbox ────────────────────────────────────────────

  function initLightbox() {
    let activeBackdrop = null;
    let lastTrigger = null;

    function closeLightbox() {
      if (!activeBackdrop) return;
      activeBackdrop.remove();
      activeBackdrop = null;
      document.removeEventListener("keydown", onKeyDown);
      if (lastTrigger && typeof lastTrigger.focus === "function") {
        lastTrigger.focus();
      }
      lastTrigger = null;
    }

    function onKeyDown(e) {
      if (e.key === "Escape") {
        closeLightbox();
      }
    }

    document.addEventListener("click", function (e) {
      const trigger = e.target.closest("[data-zoom-src]");
      if (!trigger) return;
      e.preventDefault();

      closeLightbox();
      lastTrigger = trigger;

      const src = trigger.getAttribute("data-zoom-src");
      const isQr = trigger.getAttribute("data-zoom-qr") === "true";
      const captionText = trigger.getAttribute("data-zoom-caption") || "";
      const titleText =
        trigger.getAttribute("data-zoom-title") ||
        (isQr ? "Google Play QR Code" : "Screenshot Preview");

      const backdrop = document.createElement("div");
      backdrop.className = "lightbox-backdrop";
      backdrop.setAttribute("role", "dialog");
      backdrop.setAttribute("aria-modal", "true");
      backdrop.setAttribute("aria-label", titleText);

      const dialog = document.createElement("div");
      dialog.className = "lightbox-dialog";

      const header = document.createElement("div");
      header.className = "lightbox-header";

      const title = document.createElement("span");
      title.className = "lightbox-title";
      title.textContent = titleText;

      const closeBtn = document.createElement("button");
      closeBtn.type = "button";
      closeBtn.className = "btn btn-secondary btn-sm";
      closeBtn.textContent = "Close";
      closeBtn.addEventListener("click", closeLightbox);

      header.appendChild(title);
      header.appendChild(closeBtn);
      dialog.appendChild(header);

      const img = document.createElement("img");
      img.className = "lightbox-img" + (isQr ? " is-qr" : "");
      img.src = src;
      img.alt = titleText;
      dialog.appendChild(img);

      if (captionText) {
        const caption = document.createElement("p");
        caption.className = "lightbox-caption";
        caption.textContent = captionText;
        dialog.appendChild(caption);
      }

      backdrop.appendChild(dialog);
      backdrop.addEventListener("click", function (ev) {
        if (ev.target === backdrop) {
          closeLightbox();
        }
      });

      document.body.appendChild(backdrop);
      activeBackdrop = backdrop;
      document.addEventListener("keydown", onKeyDown);
      closeBtn.focus();
    });
  }

  // ── Interactive Homepage Showcase & Scroll Reveal ───────────────────────

  function initScrollReveal() {
    const items = document.querySelectorAll(".reveal");
    if (!items.length) return;

    if (!("IntersectionObserver" in window)) {
      items.forEach((el) => el.classList.add("is-visible"));
      return;
    }

    const observer = new IntersectionObserver(
      function (entries) {
        entries.forEach(function (entry) {
          if (entry.isIntersecting) {
            entry.target.classList.add("is-visible");
            observer.unobserve(entry.target);
          }
        });
      },
      { threshold: 0.08, rootMargin: "0px 0px -30px 0px" }
    );

    items.forEach((el) => observer.observe(el));
  }

  function initHomeInteractive() {
    // 1. Hero Dual-Device Stage Switcher
    const stageTabs = document.querySelectorAll("[data-stage-target]");
    const stagePanes = document.querySelectorAll("[data-stage-pane]");
    stageTabs.forEach(function (tab) {
      tab.addEventListener("click", function () {
        const target = tab.getAttribute("data-stage-target");
        stageTabs.forEach(function (t) {
          const active = t === tab;
          t.classList.toggle("active", active);
          t.setAttribute("aria-selected", active ? "true" : "false");
        });
        stagePanes.forEach(function (pane) {
          pane.classList.toggle("active", pane.getAttribute("data-stage-pane") === target);
        });
      });
    });

    // 2. Interactive 6-Action Power Keypad inside Bento
    const powerKeys = document.querySelectorAll("[data-power-desc]");
    const powerReadout = document.getElementById("power-readout-text");
    if (powerKeys.length && powerReadout) {
      powerKeys.forEach(function (key) {
        key.addEventListener("click", function () {
          powerKeys.forEach((k) => k.classList.remove("is-active"));
          key.classList.add("is-active");
          powerReadout.textContent = key.getAttribute("data-power-desc") || "";
        });
      });
    }

    // 3. Interactive Full-Screen Reminder Colour & Takeover Playground
    const previewCard = document.getElementById("playground-card");
    const previewTitle = document.getElementById("playground-title");
    const swatchBtns = document.querySelectorAll("[data-rem-bg]");
    const msgBtns = document.querySelectorAll("[data-rem-msg]");
    const launchBtn = document.getElementById("btn-demo-fullscreen");

    let activeBg = "#0B1120";
    let activeFg = "#F8FAFC";
    let activeEyebrow = "#22D3EE";

    if (previewCard) {
      swatchBtns.forEach(function (btn) {
        btn.addEventListener("click", function () {
          swatchBtns.forEach((b) => b.classList.remove("active"));
          btn.classList.add("active");
          activeBg = btn.getAttribute("data-rem-bg") || "#0B1120";
          activeFg = btn.getAttribute("data-rem-fg") || "#F8FAFC";
          activeEyebrow = btn.getAttribute("data-rem-accent") || "#22D3EE";
          previewCard.style.backgroundColor = activeBg;
          previewCard.style.color = activeFg;
          const eb = previewCard.querySelector(".monitor-eyebrow");
          if (eb) eb.style.color = activeEyebrow;
        });
      });

      msgBtns.forEach(function (btn) {
        btn.addEventListener("click", function () {
          msgBtns.forEach((b) => b.classList.remove("active"));
          btn.classList.add("active");
          if (previewTitle) {
            previewTitle.textContent = btn.getAttribute("data-rem-msg") || "";
          }
        });
      });
    }

    if (launchBtn && previewTitle) {
      launchBtn.addEventListener("click", function () {
        const overlay = document.createElement("div");
        overlay.className = "demo-takeover";
        overlay.setAttribute("role", "dialog");
        overlay.setAttribute("aria-modal", "true");
        overlay.setAttribute("aria-label", "Sample full-screen PCConnect reminder");

        const card = document.createElement("div");
        card.className = "demo-takeover-card";
        card.style.backgroundColor = activeBg;
        card.style.color = activeFg;

        const eyebrow = document.createElement("div");
        eyebrow.className = "monitor-eyebrow";
        eyebrow.style.color = activeEyebrow;
        const leftEb = document.createElement("span");
        leftEb.textContent = "REMINDER · OFFICE DESKTOP";
        const rightEb = document.createElement("span");
        rightEb.style.opacity = "0.7";
        rightEb.textContent = "Press Esc to complete";
        eyebrow.appendChild(leftEb);
        eyebrow.appendChild(rightEb);

        const heading = document.createElement("h3");
        heading.style.color = activeFg;
        heading.style.fontSize = "clamp(1.6rem, 3vw, 2.25rem)";
        heading.style.lineHeight = "1.2";
        heading.style.margin = "10px 0 10px";
        heading.textContent = previewTitle.textContent;

        const timeLine = document.createElement("div");
        timeLine.className = "monitor-time";
        timeLine.textContent = "Today at 17:30 · Interactive preview";

        const actions = document.createElement("div");
        actions.className = "monitor-actions";

        const doneBtn = document.createElement("button");
        doneBtn.type = "button";
        doneBtn.className = "btn btn-primary";
        doneBtn.textContent = "Completed";

        const snoozeBtn = document.createElement("button");
        snoozeBtn.type = "button";
        snoozeBtn.className = "btn";
        snoozeBtn.style.background = "transparent";
        snoozeBtn.style.color = activeFg;
        snoozeBtn.style.borderColor = "currentColor";
        snoozeBtn.textContent = "Snooze for 10 mins";

        function dismissDemo() {
          overlay.remove();
          document.removeEventListener("keydown", onEsc);
          launchBtn.focus();
        }

        function onEsc(ev) {
          if (ev.key === "Escape") dismissDemo();
        }

        doneBtn.addEventListener("click", dismissDemo);
        snoozeBtn.addEventListener("click", dismissDemo);
        overlay.addEventListener("click", function (ev) {
          if (ev.target === overlay) dismissDemo();
        });

        actions.appendChild(doneBtn);
        actions.appendChild(snoozeBtn);
        card.appendChild(eyebrow);
        card.appendChild(heading);
        card.appendChild(timeLine);
        card.appendChild(actions);
        overlay.appendChild(card);

        document.body.appendChild(overlay);
        document.addEventListener("keydown", onEsc);
        doneBtn.focus();
      });
    }
  }

  // ── Boot ─────────────────────────────────────────────────────────────────

  document.addEventListener("DOMContentLoaded", function () {
    renderHeader();
    renderFooter();
    initCookieConsent();
    initLightbox();
    initScrollReveal();
    initHomeInteractive();

    const page = document.body.getAttribute("data-page");
    switch (page) {
      case "signup":
        initSignupPage();
        break;
      case "password-reset":
        initPasswordResetPage();
        break;
      case "verify-email":
        initVerifyEmailPage();
        break;
      case "feedback":
        initFeedbackPage();
        break;
      case "unsubscribe":
        initUnsubscribePage();
        break;
      case "account":
        initAccountPage();
        break;
    }
  });
})();
