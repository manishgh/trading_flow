(() => {
    const panel = document.getElementById('ResearchEvidencePanel');
    if (!panel) return;

    const apiFetch = window.tradingFlowFetch || window.fetch.bind(window);
    const statusBanner = document.getElementById('EvidenceStatusBanner');
    const screensBody = document.getElementById('PublishedScreensBody');
    const jobsBody = document.getElementById('EvidenceJobsBody');
    const dailySelect = document.getElementById('EvidenceDailyBarsSelect');
    const corpSelect = document.getElementById('EvidenceCorpActionsSelect');
    const sessionsSelect = document.getElementById('EvidenceSessionsSelect');
    const screenSelect = document.getElementById('EvidenceScreenSelect');
    const buildForm = document.getElementById('BuildScreenForm');
    const planForm = document.getElementById('PlanFiveMinuteForm');
    const planPreview = document.getElementById('FiveMinutePlanPreview');
    const confirmCollectBtn = document.getElementById('ConfirmCollectFiveMinuteBtn');
    const refreshBtn = document.getElementById('RefreshEvidenceBtn');

    let pendingPlan = null;

    // Displays an accessible status or error message in the top banner without interpreting HTML.
    function showBanner(text, isError) {
        if (!statusBanner) return;
        statusBanner.textContent = text;
        statusBanner.classList.toggle('error', Boolean(isError));
        statusBanner.hidden = false;
    }

    // Escapes API-supplied strings before building controlled table/option markup.
    function escapeHtml(value) {
        return String(value ?? '').replace(/[&<>"']/g, ch => ({
            '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
        }[ch]));
    }

    // Parses JSON error/ProblemDetails payloads safely, falling back to HTTP status text on non-JSON responses.
    async function readJsonAndError(res) {
        const text = await res.text();
        let body = null;
        if (text) {
            try {
                body = JSON.parse(text);
            } catch {
                body = null;
            }
        }
        if (!res.ok) {
            const detail = body?.error || body?.message || body?.detail || body?.title || `HTTP ${res.status}`;
            throw new Error(detail);
        }
        return body ?? {};
    }

    // Populates a dataset or screen <select> element while preserving any active user choice.
    function populateSelect(selectEl, items, allowBlank) {
        if (!selectEl) return;
        const current = selectEl.value;
        const options = [];
        if (allowBlank) {
            options.push('<option value="">Auto-detect / none</option>');
        }
        for (const item of items || []) {
            const id = item.datasetId || item.name || '';
            const label = item.summary ? `${id} — ${item.summary}` : id;
            options.push(`<option value="${escapeHtml(id)}">${escapeHtml(label)}</option>`);
        }
        selectEl.innerHTML = options.length > 0 ? options.join('') : '<option value="">None available</option>';
        if (current) selectEl.value = current;
    }

    // Renders published offline research screen rows with context badges and attached 5m dataset counts.
    function renderScreens(screens) {
        if (!screensBody) return;
        if (!screens || screens.length === 0) {
            screensBody.innerHTML = '<tr><td colspan="5" class="muted">No published research screens found under the configured screens root.</td></tr>';
            return;
        }
        screensBody.innerHTML = screens.map(screen => {
            const badges = [
                screen.isRanked ? '<span class="tf-pill tf-pill--accent">RANKED</span>' : '<span class="tf-pill tf-pill--muted">UNRANKED</span>',
                screen.hasFredVix ? '<span class="tf-pill tf-pill--good">VIX</span>' : '',
                screen.hasSecurityMaster ? '<span class="tf-pill tf-pill--good">SEC-MASTER</span>' : ''
            ].filter(Boolean).join(' ');
            const fiveMinCount = (screen.fiveMinuteDatasetIds || []).length;
            return `<tr>
                <td><strong>${escapeHtml(screen.name)}</strong></td>
                <td class="num">${escapeHtml(screen.from)} → ${escapeHtml(screen.to)}</td>
                <td>${badges}</td>
                <td class="num">${fiveMinCount}</td>
                <td><code>${escapeHtml((screen.manifestSha256 || '').slice(0, 14))}…</code></td>
            </tr>`;
        }).join('');
    }

    // Renders recent durable research_evidence jobs with status pills and UTC creation timestamps.
    function renderJobs(jobs) {
        if (!jobsBody) return;
        if (!jobs || jobs.length === 0) {
            jobsBody.innerHTML = '<tr><td colspan="5" class="muted">No recent research evidence jobs.</td></tr>';
            return;
        }
        jobsBody.innerHTML = jobs.map(job => {
            const tone = job.status === 'Completed' ? 'tf-pill--good'
                : job.status === 'Failed' ? 'tf-pill--bad'
                : 'tf-pill--accent';
            const detail = job.errorMessage || job.message || job.stage || '';
            return `<tr>
                <td><strong>${escapeHtml(job.label)}</strong><br /><small class="muted"><code>${escapeHtml((job.jobId || '').slice(0, 8))}</code></small></td>
                <td><code>${escapeHtml(job.kind)}</code></td>
                <td><span class="tf-pill ${tone}">${escapeHtml(job.status)}</span></td>
                <td>${escapeHtml(detail)}</td>
                <td class="num">${escapeHtml((job.createdAtUtc || '').replace('T', ' ').slice(0, 19))}</td>
            </tr>`;
        }).join('');
    }

    // Fetches catalog dataset choices, published screens, and recent evidence jobs from the server.
    async function loadOptions(forceRefresh = false) {
        try {
            const url = forceRefresh
                ? '/api/v1/backtests/research-screens/options?refresh=true'
                : '/api/v1/backtests/research-screens/options';
            const res = await apiFetch(url);
            const data = await readJsonAndError(res);
            populateSelect(dailySelect, data.dailyBars, false);
            populateSelect(corpSelect, data.corporateActions, false);
            populateSelect(sessionsSelect, data.exchangeSessions, true);
            populateSelect(screenSelect, data.publishedScreens, false);
            renderScreens(data.publishedScreens);
            renderJobs(data.recentJobs);
        } catch (err) {
            showBanner(`Could not load research evidence options: ${err.message}`, true);
        }
    }

    if (buildForm) {
        buildForm.addEventListener('submit', async (event) => {
            event.preventDefault();
            const fd = new FormData(buildForm);
            const payload = {
                screenName: String(fd.get('screenName') || '').trim(),
                dailyBarsDatasetId: String(fd.get('dailyBarsDatasetId') || '').trim(),
                corporateActionsDatasetId: String(fd.get('corporateActionsDatasetId') || '').trim(),
                exchangeSessionsDatasetId: String(fd.get('exchangeSessionsDatasetId') || '').trim() || null,
                from: String(fd.get('from') || ''),
                to: String(fd.get('to') || ''),
                minPrice: Number(fd.get('minPrice') || 5),
                minAverageDollarVolume: Number(fd.get('minAverageDollarVolume') || 20000000)
            };
            try {
                const res = await apiFetch('/api/v1/backtests/research-screens/build', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify(payload)
                });
                const body = await readJsonAndError(res);
                showBanner(`Queued screen build '${payload.screenName}' (Job ${body.jobId}).`, false);
                await loadOptions();
            } catch (err) {
                showBanner(`Screen build rejected: ${err.message}`, true);
            }
        });
    }

    if (planForm) {
        planForm.addEventListener('submit', async (event) => {
            event.preventDefault();
            pendingPlan = null;
            if (confirmCollectBtn) confirmCollectBtn.disabled = true;
            const fd = new FormData(planForm);
            const payload = {
                screenName: String(fd.get('screenName') || '').trim(),
                priorSessions: Number(fd.get('priorSessions') || 21),
                from: String(fd.get('from') || '').trim() || null,
                to: String(fd.get('to') || '').trim() || null
            };
            try {
                const res = await apiFetch('/api/v1/backtests/research-screens/plan-5m', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify(payload)
                });
                const body = await readJsonAndError(res);
                if (body.alreadyComplete) {
                    if (planPreview) {
                        planPreview.textContent = '5-minute bars are already complete in the catalog for this screen window. No download is needed.';
                    }
                    showBanner('Step 1 dry-run complete: 5-minute bars are already covered for this screen window.', false);
                    return;
                }

                pendingPlan = {
                    planFileName: body.planFileName || body.fileName,
                    expectedRequestSha256: body.requestSha256
                };
                const estimates = [
                    body.missingStockSessions != null ? `${body.missingStockSessions} missing stock-sessions` : null,
                    body.estimatedBars != null ? `~${Number(body.estimatedBars).toLocaleString()} bars` : null,
                    body.estimatedDownloadMegabytes != null ? `~${Number(body.estimatedDownloadMegabytes).toFixed(1)} MB` : null,
                    body.httpRequestBatchCount != null ? `${body.httpRequestBatchCount} HTTP batches` : null
                ].filter(Boolean).join(' · ');

                if (planPreview) {
                    planPreview.innerHTML = `<strong>Dry-run plan ready:</strong> <code>${escapeHtml(pendingPlan.planFileName)}</code> · SHA-256 <code>${escapeHtml((pendingPlan.expectedRequestSha256 || '').slice(0, 16))}…</code>${estimates ? `<br /><span>${escapeHtml(estimates)}</span>` : ''}`;
                }
                if (confirmCollectBtn && pendingPlan.planFileName && pendingPlan.expectedRequestSha256) {
                    confirmCollectBtn.disabled = false;
                }
                showBanner('Step 1 dry-run 5m collection plan created. Review estimates and click Step 2 to confirm.', false);
            } catch (err) {
                showBanner(`Dry-run 5m plan failed: ${err.message}`, true);
            }
        });
    }

    if (confirmCollectBtn) {
        confirmCollectBtn.addEventListener('click', async () => {
            if (!pendingPlan) return;
            confirmCollectBtn.disabled = true;
            try {
                const res = await apiFetch('/api/v1/backtests/research-screens/collect-5m', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify(pendingPlan)
                });
                const body = await readJsonAndError(res);
                showBanner(`Queued 5m bar collection job ${body.jobId}.`, false);
                pendingPlan = null;
                await loadOptions();
            } catch (err) {
                showBanner(`5m bar collection failed: ${err.message}`, true);
                confirmCollectBtn.disabled = false;
            }
        });
    }

    if (refreshBtn) {
        refreshBtn.addEventListener('click', () => loadOptions(true));
    }

    loadOptions();
})();
