<script setup lang="ts">
import BHeader from '@/components/site/b/BHeader.vue'
import BFooter from '@/components/site/b/BFooter.vue'
import { useSiteTheme } from '@/composables/useSiteTheme'
import '@/assets/site-b.css'

useSiteTheme()
</script>

<template>
<div class="site b">
<BHeader />
<main class="wrap hire">
    <header class="h-hero">
      <div><span class="h-status-pill"><i aria-hidden="true"></i>Open to permanent and contract roles · Spain / EU (Remote or Hybrid)</span></div>
      <h1>Razvan Daniel Predescu</h1>
      <p class="h-subtitle">Senior Platform &amp; AI Engineer · .NET · Azure · Kubernetes · Terraform · AI Agents</p>
      <p class="h-lede">
        Platform and AI engineer with 15+ years in .NET and cloud. I build and run systems end to end: AI agents on Microsoft Agent Framework and Azure AI Foundry, Kubernetes (AKS) with Helm and Terraform, secure CI/CD, and the .NET services underneath.
      </p>
      <div class="h-meta">
        <span>Based in Spain</span>
        <span>EU work authorization</span>
        <span>English (Fluent) · Romanian (Native) · Spanish (Basic)</span>
      </div>
      <div class="h-row">
        <a href="mailto:razvan.predescu@automaton.monster" class="h-btn h-p">Email razvan.predescu@automaton.monster →</a>
        <a href="https://www.linkedin.com/in/razvan-daniel-predescu-3b344776" target="_blank" rel="noopener" class="h-btn">LinkedIn</a>
        <a href="https://github.com/rzvdaniel" target="_blank" rel="noopener" class="h-btn">GitHub</a>
      </div>
    </header>

    <section>
      <div class="h-sec-head">
        <p class="h-eye">What I do</p>
        <h2>End-to-end engineering, from architecture to production</h2>
      </div>
      <div class="h-grid-3">
        <article class="h-card">
          <h3>AI Engineering &amp; Agents</h3>
          <p>Production AI agents with Microsoft Agent Framework, Azure AI Foundry, MCP servers, and multi-agent delivery pipelines with automated review and merge gates.</p>
        </article>
        <article class="h-card">
          <h3>.NET Backend &amp; APIs</h3>
          <p>15+ years building .NET 10/8, ASP.NET Core microservices, .NET Aspire, SignalR, NServiceBus, RabbitMQ, and public developer SDKs.</p>
        </article>
        <article class="h-card">
          <h3>Platform, Cloud &amp; DevOps</h3>
          <p>Azure (AKS, Entra ID, Key Vault), AWS, Kubernetes/Helm, Terraform, Docker, Traefik, and hardened CI/CD in Azure DevOps and GitHub Actions.</p>
        </article>
      </div>
    </section>

    <section>
      <div class="h-sec-head">
        <p class="h-eye">Featured open-source project</p>
        <h2>Automaton — A Small Cloud of Your Own</h2>
      </div>
      <article class="h-card h-featured">
        <p>
          Designed, built, and operate an open-source self-hosted platform (<a class="h-link" href="https://automaton.monster">automaton.monster</a>) that turns ordinary Linux servers into a small private cloud: apps, APIs, and scheduled jobs with automatic HTTPS, sign-in, secrets, backups, monitoring, logs, and an MCP server for AI assistants.
        </p>
        <p>
          I also built its multi-agent delivery pipeline: agents pick issues from a GitHub project board, implement them, and pass an independent review, a separate security review, and an automated merge gate—while I own the architecture, issues, and every production release.
        </p>
        <div class="h-stats">
          <div class="h-stat"><b>250+</b><span>Server releases shipped</span></div>
          <div class="h-stat"><b>1,400+</b><span>Automated tests</span></div>
          <div class="h-stat"><b>OWASP ZAP</b><span>+ nmap release scans</span></div>
          <div class="h-stat"><b>MCP</b><span>AI assistant integration</span></div>
        </div>
        <div class="h-tags">
          <span class="h-tag">C# / .NET</span><span class="h-tag">ASP.NET Core</span><span class="h-tag">SignalR</span>
          <span class="h-tag">RabbitMQ</span><span class="h-tag">PostgreSQL</span><span class="h-tag">Vue 3</span>
          <span class="h-tag">Docker</span><span class="h-tag">Traefik</span><span class="h-tag">GitHub Actions</span><span class="h-tag">MCP</span>
        </div>
        <div class="h-row" style="margin-top:6px">
          <a class="h-link" href="https://github.com/rzvdaniel/automaton" target="_blank" rel="noopener">Browse source on GitHub →</a>
          <a class="h-link" href="https://github.com/rzvdaniel/automaton/blob/main/scripts/install-automaton.sh" target="_blank" rel="noopener">One-command installer →</a>
          <a class="h-link" href="/docs/backup-restore">Backup &amp; restore docs →</a>
        </div>
      </article>
    </section>

    <section>
      <div class="h-sec-head">
        <p class="h-eye">Experience</p>
        <h2>Recent roles</h2>
      </div>
      <div class="h-exp-list">
        <article class="h-exp">
          <div class="h-exp-top">
            <div class="h-exp-role">Software Engineer, Core Platform · LanguageWire</div>
            <div class="h-exp-when">2026</div>
          </div>
          <div class="h-exp-loc">Spain, Remote · .NET, Azure &amp; AI</div>
          <ul>
            <li>Owned the architecture (ADR) and end-to-end delivery of an AI Project Scoping Assistant (.NET 10, Microsoft Agent Framework, Azure AI Foundry, Vue 3) including review UI, Terraform, and ops docs.</li>
            <li>Modernized core .NET microservices on .NET Aspire and hardened Azure Pipelines CI/CD with short-lived Helm/ACR tokens and least-privilege Entra ID access.</li>
          </ul>
          <div class="h-tags">
            <span class="h-tag">.NET 10</span><span class="h-tag">Agent Framework</span><span class="h-tag">Azure AI Foundry</span>
            <span class="h-tag">.NET Aspire</span><span class="h-tag">AKS / Helm</span><span class="h-tag">Terraform</span><span class="h-tag">Vue 3</span>
          </div>
        </article>

        <article class="h-exp">
          <div class="h-exp-top">
            <div class="h-exp-role">SDK Software Engineer (.NET &amp; REST APIs) · Sinch</div>
            <div class="h-exp-when">2025 – 2026</div>
          </div>
          <div class="h-exp-loc">Spain · Communications platform</div>
          <ul>
            <li>Developed and maintained the public Sinch .NET SDK used by customers for messaging and communications APIs.</li>
            <li>Designed AI-driven workflows analyzing OpenAPI specs to generate SDK synchronization reports and cut manual review effort.</li>
          </ul>
          <div class="h-tags">
            <span class="h-tag">.NET / C#</span><span class="h-tag">REST APIs</span><span class="h-tag">OpenAPI</span><span class="h-tag">MCP</span>
          </div>
        </article>

        <article class="h-exp">
          <div class="h-exp-top">
            <div class="h-exp-role">Full Stack Engineer (Monopoly Go) · Scopely</div>
            <div class="h-exp-when">2024 – 2025</div>
          </div>
          <div class="h-exp-loc">Spain · Live game operations</div>
          <ul>
            <li>Built internal operations tools and backend services for live events, tournaments, and in-game reward systems supporting high-volume live operations.</li>
          </ul>
          <div class="h-tags">
            <span class="h-tag">.NET / C#</span><span class="h-tag">MySQL</span><span class="h-tag">Redis</span><span class="h-tag">Angular</span><span class="h-tag">Blazor</span><span class="h-tag">AWS</span><span class="h-tag">Docker</span>
          </div>
        </article>

        <article class="h-exp">
          <div class="h-exp-top">
            <div class="h-exp-role">Senior Software Engineer · Compliance Solutions Strategies (CSS)</div>
            <div class="h-exp-when">2021 – 2024</div>
          </div>
          <div class="h-exp-loc">Ireland · Financial regulatory reporting</div>
          <ul>
            <li>Designed and built message-based backend services for regulatory reporting and financial compliance workflows using .NET Core, NServiceBus, SQL Server, React, and Azure.</li>
          </ul>
        </article>

        <article class="h-exp">
          <div class="h-exp-top">
            <div class="h-exp-role">Earlier Roles · Vizor, Communicraft, Data Ireland, Slainte Healthcare</div>
            <div class="h-exp-when">2007 – 2021</div>
          </div>
          <div class="h-exp-loc">Ireland &amp; Romania · RegTech, Telecom, Healthcare, Enterprise .NET</div>
          <p>14 years building enterprise .NET, SQL Server, and Azure systems across regulatory supervision, telecom asset visualization, business intelligence, and unified clinical patient records.</p>
        </article>
      </div>
    </section>

    <section>
      <div class="h-sec-head">
        <p class="h-eye">Stack</p>
        <h2>Technical skills</h2>
      </div>
      <div class="h-skills">
        <div class="h-skill-row"><b>AI Engineering</b><span>Microsoft Agent Framework, Azure AI Foundry, OpenAI / Claude / Gemini, MCP, custom AI agents, multi-agent delivery pipelines</span></div>
        <div class="h-skill-row"><b>Platform &amp; DevOps</b><span>Azure (AKS, Entra ID, Key Vault), AWS, Docker, Kubernetes/Helm, Terraform, Traefik, Azure DevOps, GitHub Actions, Jenkins</span></div>
        <div class="h-skill-row"><b>.NET</b><span>C#, .NET 10/8, ASP.NET Core, REST APIs, Microservices, .NET Aspire, SignalR, NServiceBus, RabbitMQ</span></div>
        <div class="h-skill-row"><b>Data &amp; Frontend</b><span>SQL Server, PostgreSQL, MySQL, Redis, MongoDB · Vue 3, Angular, React, Blazor, TypeScript</span></div>
      </div>
    </section>

    <section class="h-cta-box">
      <p class="h-eye">Let's talk</p>
      <h2>Looking for a Senior Platform, .NET, or AI Engineer?</h2>
      <p>Based in Spain with full EU work authorization, available for remote or hybrid roles across Spain and the EU.</p>
      <div class="h-row" style="justify-content:center">
        <a href="mailto:razvan.predescu@automaton.monster" class="h-btn h-p">razvan.predescu@automaton.monster →</a>
        <a href="https://www.linkedin.com/in/razvan-daniel-predescu-3b344776" target="_blank" rel="noopener" class="h-btn">LinkedIn</a>
        <a href="https://github.com/rzvdaniel" target="_blank" rel="noopener" class="h-btn">GitHub</a>
      </div>
    </section>
</main>
<BFooter />
</div>
</template>

<style>
.site.b .hire { --ok-wash: color-mix(in srgb, var(--ok) 12%, transparent); }
.site.b .hire h1, .site.b .hire h2, .site.b .hire h3, .site.b .hire p, .site.b .hire ul { margin: 0; }
.site.b .hire a { text-decoration: none; }
.site.b .hire section, .site.b .hire header { padding: 0; border: 0; }
.site.b .hire .h-btn { display: inline-flex; align-items: center; gap: 8px; border: 1.5px solid var(--ink); border-radius: 10px; padding: 10px 18px; font-weight: 600; font-size: 15px; transition: transform .12s ease; }
.site.b .hire .h-btn.h-p { background: var(--brand); border-color: var(--brand); color: #17181c; }
.site.b .hire .h-btn.h-sm { padding: 7px 14px; font-size: 14px; }
.site.b .hire .h-btn:hover { transform: translateY(-1px); }
.site.b .hire .h-eye { font-size: 12px; font-weight: 700; letter-spacing: .12em; text-transform: uppercase; color: var(--brand-ink); }
.site.b .hire .h-status-pill { display: inline-flex; align-items: center; gap: 8px; padding: 5px 12px; border-radius: 999px; background: var(--ok-wash); color: var(--ok); font-size: 13px; font-weight: 700; }
.site.b .hire .h-status-pill i { width: 7px; height: 7px; border-radius: 50%; background: var(--ok); display: block; }
.site.b .hire { display: grid; gap: 64px; padding-block: 56px 80px; }
.site.b .hire header.h-hero { display: grid; gap: 18px; }
.site.b .hire header.h-hero h1 { font-size: clamp(2.1rem, 4.8vw, 3.3rem); font-weight: 800; max-width: 20ch; }
.site.b .hire .h-subtitle { font-size: 1.05rem; font-weight: 600; color: var(--brand-ink); }
.site.b .hire .h-lede { font-size: 1.12rem; color: var(--soft); max-width: 64ch; }
.site.b .hire .h-meta { display: flex; flex-wrap: wrap; gap: 8px 20px; font-size: 14px; color: var(--soft); padding-top: 4px; }
.site.b .hire .h-meta span::before { content: "· "; color: var(--brand); font-weight: 800; }
.site.b .hire .h-meta span:first-child::before { content: ""; }
.site.b .hire .h-row { display: flex; gap: 12px; flex-wrap: wrap; margin-top: 8px; }
.site.b .hire .h-sec-head { display: grid; gap: 8px; margin-bottom: 22px; }
.site.b .hire h2 { font-size: clamp(1.5rem, 3vw, 2rem); font-weight: 800; }
.site.b .hire .h-grid-3 { display: grid; gap: 16px; grid-template-columns: repeat(3, minmax(0, 1fr)); }
.site.b .hire .h-grid-2 { display: grid; gap: 16px; grid-template-columns: repeat(2, minmax(0, 1fr)); }
.site.b .hire .h-card { background: var(--card); border: 1px solid var(--line); border-radius: 16px; padding: 24px; display: grid; gap: 10px; align-content: start; }
.site.b .hire .h-card.h-featured { border: 2px solid var(--brand); background: var(--card); }
.site.b .hire .h-card h3 { font-size: 1.12rem; font-weight: 700; }
.site.b .hire .h-card p { color: var(--soft); font-size: 15px; }
.site.b .hire .h-card a.h-link { color: var(--brand-ink); font-weight: 600; font-size: 14px; text-decoration: underline; text-underline-offset: 3px; }
.site.b .hire .h-stats { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 12px; margin-top: 6px; }
.site.b .hire .h-stat { padding: 14px; border-radius: 12px; background: var(--panel); border: 1px solid var(--line); }
.site.b .hire .h-stat b { display: block; font-size: 1.35rem; font-weight: 800; line-height: 1.15; }
.site.b .hire .h-stat span { display: block; font-size: 12px; color: var(--soft); margin-top: 4px; }
.site.b .hire .h-exp-list { display: grid; gap: 14px; }
.site.b .hire .h-exp { background: var(--card); border: 1px solid var(--line); border-radius: 16px; padding: 22px 24px; display: grid; gap: 8px; }
.site.b .hire .h-exp-top { display: flex; align-items: baseline; justify-content: space-between; gap: 12px; flex-wrap: wrap; }
.site.b .hire .h-exp-role { font-size: 1.08rem; font-weight: 700; }
.site.b .hire .h-exp-when { font: 600 13px var(--mono); color: var(--soft); }
.site.b .hire .h-exp-loc { font-size: 13px; color: var(--brand-ink); font-weight: 600; }
.site.b .hire .h-exp ul { padding-left: 18px; color: var(--soft); display: grid; gap: 6px; font-size: 15px; margin-top: 4px; }
.site.b .hire .h-tags { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 6px; }
.site.b .hire .h-tag { font: 500 12px var(--mono); padding: 3px 9px; border-radius: 6px; background: var(--panel); border: 1px solid var(--line); color: var(--soft); }
.site.b .hire .h-skills { display: grid; gap: 12px; }
.site.b .hire .h-skill-row { display: grid; grid-template-columns: 170px 1fr; gap: 12px; padding: 14px 18px; border-radius: 12px; background: var(--card); border: 1px solid var(--line); align-items: baseline; }
.site.b .hire .h-skill-row b { font-size: 14px; color: var(--ink); }
.site.b .hire .h-skill-row span { font-size: 14px; color: var(--soft); }
.site.b .hire .h-cta-box { background: var(--panel); border: 1px solid var(--line); border-radius: 18px; padding: 36px 28px; display: grid; gap: 14px; text-align: center; justify-items: center; }
.site.b .hire .h-cta-box p { color: var(--soft); max-width: 54ch; }
@media (max-width: 820px) {
.site.b .hire .h-grid-3, .site.b .hire .h-grid-2 { grid-template-columns: 1fr; }
.site.b .hire .h-stats { grid-template-columns: repeat(2, minmax(0, 1fr)); }
.site.b .hire .h-skill-row { grid-template-columns: 1fr; gap: 4px; }
}
</style>
