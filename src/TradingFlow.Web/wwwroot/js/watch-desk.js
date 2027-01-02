// Render live stock observations and delegate order entry to the shared reviewed popup.
(() => {
    'use strict';
    const el = id => document.getElementById('watch-' + id);
    if (!el('source')) return;
    let page = 0, listView = crypto.randomUUID(), showAllLists = false, openSource = '', searchTimer, strategyChoices = [], strategyCheckSignature = '', strategyLoadError = '';
    let currentJob = null, currentStocks = new Map(), currentSignature = '', currentSubmitting = false, currentFailure = '';
    const assessmentSubmissions = new Map();
    const desk = document.querySelector(".watch-desk");
    const isAdministrator = desk.dataset.administrator === "true";
    const operator = desk.dataset.operator;
    let stream, generation = 0, snapshot, selected, newsForAll = true, catalog = [], newsSignature = '', connected = false;
    const rowNodes = new Map();
    // Display helpers in their own files; each reads the Desk's current state through the functions given here.
    const { money, number, when, shortTime } = window.TradingFlowDeskFormat;
    // Prices on the narrow Sell and Buy buttons: no currency sign, four decimals below one dollar.
    const tradePrice = { format: value => value.toLocaleString(undefined, { minimumFractionDigits: value < 1 ? 4 : 2, maximumFractionDigits: value < 1 ? 4 : 2 }) };
    const text = (id, value) => { const node = el(id); if (node) node.textContent = value; };
    const { isStreaming, stopQuoteSocket, onQuoteView, mergeLiveQuote, quoteSocketSummary, resetQuoteView } = window.createDeskQuoteStream({
        getGeneration: () => generation, getSnapshot: () => snapshot, getSelected: () => selected,
        patchRow: row => patchRow(row), renderFocus: () => renderFocus(), updateHealth: () => updateHealth()
    });
    const { shownPrice, usesLastTrade, priceIsOld, dailyTechnical, dailyTechnicalDetail, renderDailyCells, renderTrendCell, showMorningView, renderMorningCells, formatRowDayChange, renderChangeHeader } =
        window.createDeskMarketView({ el, getSnapshot: () => snapshot, isConnected: () => connected });
    const { renderStudyPills, renderAtrPill, renderVolatilityPill, toggleDeskHighlight,
        updateFocusInfoTooltip, syncChart, syncChartLiveQuote, clearChartTradePlan, syncChartTradePlan, disposeChart } = window.createDeskChartPanel({
        el, getSelectedRow: () => snapshot?.rows.find(x => x.membership.symbol === selected) || null,
        selectedStrategyChoice: () => selectedStrategyChoice(), spreadDetail: row => spreadDetail(row), shownPrice, usesLastTrade
    });
    const returnKey = 'tradingflow.desk.return';
    const allLists = 'show-all-lists';
    const incoming = new URLSearchParams(location.search);
    const environment = (incoming.get('env') || 'paper').toLowerCase();
    const strategyKeys = ['strategyId','semanticVersion','contentSha256','runId'];
    const viewKeys = ['source','search','page','sort','view','symbol','order','preparationKey',...strategyKeys];
    const rememberedEntry = history.state?.deskObserved===true;
    if(rememberedEntry&&history.state.deskOperator!==operator){
        for(const key of viewKeys)incoming.delete(key);
        const clean=new URL(location.href);
        clean.search=incoming.toString();
        history.replaceState(null,'',clean);
    }
    const explicit = !rememberedEntry&&viewKeys.some(key=>incoming.has(key));
    const savedDesk = explicit ? null : readDeskReturn();
    const reviewKey = savedDesk?.preparationKey || incoming.get('preparationKey');
    let started = false, restoredView = false;
    // Bound the saved preferences to the same authenticated operator and environment in this tab.
    function readDeskReturn(){
        try{
            const json=sessionStorage.getItem(returnKey);
            if(!json||json.length>4096)return null;
            const value=JSON.parse(json);
            if(!operator||!value||value.operator!==operator||value.environment!==environment)return null;
            const state={};
            for(const [key,limit] of [['source',256],['search',80],['sort',32],['view',32],['selected',20],
                ['strategyId',128],['semanticVersion',64],['contentSha256',64],['runId',64],['preparationKey',512]]){
                if(typeof value[key]==='string'&&value[key].length<=limit)state[key]=value[key];
            }
            for(const key of ['page','scrollY','tableLeft','tableTop','newsTop']){
                const limit=key==='page'?10000:10000000;
                if(Number.isFinite(value[key])&&value[key]>=0&&value[key]<=limit)state[key]=Math.floor(value[key]);
            }
            if(/^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/.test(value.listView))state.listView=value.listView;
            state.newsForAll=value.newsForAll!==false;
            state.evidenceOpen=value.evidenceOpen===true;
            return state;
        }catch{return null;}
    }

    // Retain navigation and display selections without serializing observations or order workflow state.
    function captureDeskReturn(){
        const choice=selectedStrategyChoice(), table=document.querySelector('.watch-table-scroll');
        const url='/Desk'+(incoming.has('env')?'?env='+encodeURIComponent(environment):'');
        return {url,operator,environment,source:el('source').value,search:el('search').value,sort:el('sort').value,view,page,listView,selected,newsForAll,
            strategyId:choice?.strategy.strategyId,semanticVersion:choice?.strategy.semanticVersion,
            contentSha256:choice?.strategy.contentSha256,runId:choice?.candidateRunId,
            preparationKey:el('source').value==='prepared'?reviewKey:undefined,evidenceOpen:el('evidence')?.open,
            scrollY:window.scrollY,tableLeft:table.scrollLeft,tableTop:table.scrollTop,newsTop:el('news').scrollTop};
    }

    // Mirrors whether a strategy is selected onto .watch-table so the Strategy column stays hidden until chosen.
    function syncTableStrategyState(){
        const table = document.querySelector('.watch-table');
        if (table) table.dataset.hasStrategy = el('strategy').value !== '' ? 'true' : 'false';
    }

    // Switches the mid-width (720px–1439px) Desk detail pane between the Chart and Why & Ticket views.
    function setActiveDeskPane(pane){
        const grid = desk.querySelector('.watch-grid');
        const next = pane === 'inspector' ? 'inspector' : 'chart';
        if (grid) grid.dataset.activePane = next;
        for (const button of desk.querySelectorAll('[data-desk-pane]')) {
            button.setAttribute('aria-selected', String(button.dataset.deskPane === next));
        }
    }

    // Write only view state when leaving this document, including links handled before pagehide.
    function saveDeskReturn(){
        if(!started||!operator)return;
        try{sessionStorage.setItem(returnKey,JSON.stringify(captureDeskReturn()));}catch{/* Storage may be unavailable. */}
    }

    // Apply a saved selected symbol only after the current page and view prove that it is present.
    function restoreDeskSelection(state){
        const row=snapshot.rows.find(item=>item.membership.symbol===state.selected);
        if(!row||!inView(row)||!matchesSearch(row,el('search').value.toUpperCase().trim()))return;
        selected=row.membership.symbol;
        newsForAll=state.newsForAll!==false;
        if(el('evidence'))el('evidence').open=state.evidenceOpen===true;
    }

    // Restore scroll once the first accepted snapshot has laid out the stock list and selected panel.
    function restoreDeskScroll(state, version){
        requestAnimationFrame(()=>{
            if(version!==generation)return;
            const table=document.querySelector('.watch-table-scroll');
            table.scrollLeft=state.tableLeft||0;
            table.scrollTop=state.tableTop||0;
            el('news').scrollTop=state.newsTop||0;
            window.scrollTo(0,state.scrollY||0);
        });
    }
    async function api(path, body) {
        const response = await window.tradingFlowFetch('/api/desk/' + path, body === undefined ? {} : {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)});
        if (!response.ok) { let message; try { message=(await response.json()).message; } catch {} throw new Error(message || 'Unable to complete this request. Sign in again or retry.'); }
        return response.json();
    }
    // Load the short group list with an explicit optgroup for every item. The last entry shows all other lists; a chosen one stays listed.
    async function sources(chosen, strictPrepared = true) {
        catalog = await api('sources');
        const prepared=await readPreparedOption();
        el('source').replaceChildren();el('add-list').replaceChildren();
        if(prepared) catalog.push(prepared);
        for(const item of catalog)if(item.key.startsWith('wishlist:'))el('add-list').add(new Option(item.name,item.key.slice(9)));
        const isShort=!showAllLists&&catalog.some(x=>x.isOnShortList);
        const shown=isShort?catalog.filter(x=>x.isOnShortList||x.key===chosen||x.key==='prepared'):catalog;
        const groups=[...new Set(shown.map(x=>x.group||'Overview'))];
        for (const group of groups) {
            const optgroup=document.createElement('optgroup');
            optgroup.label=group;
            for (const item of shown.filter(x=>(x.group||'Overview')===group)) optgroup.append(new Option(item.name,item.key));
            el('source').append(optgroup);
        }
        if(isShort)el('source').add(new Option('Show all lists…',allLists));
        if(chosen==='prepared'&&!prepared&&strictPrepared){
            el('source').selectedIndex=-1;
            throw new Error('This preparation review could not be read. Retry or choose another source.');
        }
        el('source').value=shown.some(x=>x.key===chosen)?chosen:isShort?shown[0].key:'all';
    }
    // A review key from the address is only a lookup token; the server verifies its owner.
    async function readPreparedOption(){
        if(!reviewKey)return null;
        try{
            const response=await window.tradingFlowFetch('/api/v1/preparation/accepted?key='+encodeURIComponent(reviewKey),
                {signal:AbortSignal.timeout(5000)});
            if(!response.ok)return null;
            const review=await response.json();
            return {key:'prepared',name:'Reviewed preparation',group:'Prepared',description:'Saved revision '+review.parentRevisionId,expiresAtUtc:review.expiresAtUtc};
        }catch{return null;}
    }
    // Trims verbose "RESEARCH " prefixes and parenthetical gate prose for compact strategy picker labels.
    function shortStrategyName(name) {
        return String(name || '').replace(/^\s*RESEARCH\s+/i, '').replace(/\s*\([^)]*\)\s*$/, '').trim() || String(name || '');
    }
    // Load exact current strategies and recorded runs grouped by trade direction (Long / Short) with full provenance in option titles.
    async function loadStrategies(requested) {
        const response = await window.tradingFlowFetch('/api/v1/desk/strategy-choices');
        if (!response.ok) throw new Error('Strategy list unavailable. Retry to load recorded evaluations.');
        strategyChoices = await response.json();
        strategyLoadError = '';
        const picker = el('strategy');
        picker.replaceChildren(new Option('Select a strategy', ''));
        const buckets = new Map([['Long', []], ['Short', []], ['Other', []]]);
        let matchedValue = '';
        strategyChoices.forEach((choice, index) => {
            const direction = String(choice.direction || '').toLowerCase();
            const bucketName = direction === 'long' ? 'Long' : direction === 'short' ? 'Short' : 'Other';
            const shortDisplayName = shortStrategyName(choice.name);
            const label = `${shortDisplayName} · v${choice.strategy.semanticVersion}${choice.candidateRunId ? ' · recorded' : ''}`;
            const option = new Option(label, String(index));
            const runDetail = choice.candidateRunId
                ? `Run ${choice.candidateRunId} (${choice.mode}, ${when(choice.runStartedAtUtc)})`
                : 'Current data';
            option.title = `${choice.name} · ${choice.strategy.strategyId} · v${choice.strategy.semanticVersion} · SHA-256 ${choice.strategy.contentSha256} · ${runDetail}`;
            buckets.get(bucketName).push(option);
            if (requested.get('strategyId') === choice.strategy.strategyId && requested.get('semanticVersion') === choice.strategy.semanticVersion &&
                requested.get('contentSha256') === choice.strategy.contentSha256 && (requested.get('runId') || '') === (choice.candidateRunId || '')) {
                matchedValue = String(index);
            }
        });
        for (const [label, options] of buckets) {
            if (!options.length) continue;
            const group = document.createElement('optgroup');
            group.label = label;
            group.append(...options);
            picker.append(group);
        }
        if (matchedValue) picker.value = matchedValue;
    }
    // Preserve the exact selected strategy/run in links and streamed requests.
    function strategyQuery(query) {
        const choice = el('strategy').value === '' ? null : strategyChoices[Number(el('strategy').value)];
        strategyKeys.forEach(key => query.delete(key));
        if (choice) {
            Object.entries(choice.strategy).forEach(([key, value]) => query.set(key, value));
            if (choice.candidateRunId) query.set('runId', choice.candidateRunId);
        }
        const statusNode = el('strategy-status');
        text('strategy-status', strategyLoadError || (choice ? choice.name + ' · v' + choice.strategy.semanticVersion +
            (choice.candidateRunId ? ' · Run ' + choice.candidateRunId + ' · recorded evaluations' :
                restoredView ? ' · Refresh to collect current checks.' : ' · Collecting current checks…') :
            'Select a strategy to collect data and see its checks for each stock.'));
        if (statusNode) {
            statusNode.hidden = !choice && !strategyLoadError;
            statusNode.title = choice ? `${choice.strategy.strategyId} · v${choice.strategy.semanticVersion} · SHA-256 ${choice.strategy.contentSha256}` : '';
        }
        syncTableStrategyState();
        return query;
    }
    // Reconnect observations with the selected exact strategy; old rows are cleared before a new response arrives.
    function connect(restore = null, readOnlyReturn = !!restore) {
        // Every request already carries the typed search, so a search still waiting must not reset the page afterwards.
        clearTimeout(searchTimer);
        restoredView=readOnlyReturn;
        if(!restoredView&&currentJob&&['queued','running'].includes(currentJob.status))cancelAssessment(currentJob.jobId).catch(()=>{});
        currentJob=null;currentStocks=new Map();currentSignature='';currentSubmitting=false;currentFailure='';el('strategy-refresh').disabled=false;
        stream?.close();stopQuoteSocket();resetQuoteView();const version=++generation;connected=false;snapshot=null;selected=null;newsForAll=true;newsSignature='';strategyCheckSignature='';rowNodes.clear();el('rows').replaceChildren();
        clearChartTradePlan();
        syncChart(null);
        el('focus-content').hidden=true;if(el('focus-info'))el('focus-info').hidden=true;if(el('focus-trade'))el('focus-trade').hidden=true;if(el('focus-controls'))el('focus-controls').hidden=true;if(el('inspector-body'))el('inspector-body').hidden=true;if(el('inspector-empty'))el('inspector-empty').hidden=false;text('symbol','Choose a stock');text('name','Select a row to inspect its news, technicals and holding.');
        el('list-status').hidden=true;el('retry').hidden=true;text('connection','Connecting · live quotes');el('warning').hidden=true;renderStatusLine('macro-posture',null);renderStatusLine('automatic-buyer',null);el('empty').hidden=false;el('empty').querySelector('strong').textContent='Loading stocks…';
        text('count','— stocks');el('news-list').replaceChildren();
        openSource=el('source').value;
        const isMorning=el('sort').value==='morning';
        showMorningView(isMorning);el('morning').setAttribute('aria-pressed',String(isMorning));renderStatusLine('morning-status',null);
        const source=catalog.find(x=>x.key===el('source').value);text('title',source?.name||'All followed stocks');text('description',source?.description||'');
        const url=new URL(location.href);
        url.searchParams.set('source',el('source').value);
        strategyQuery(url.searchParams);
        history.replaceState({...history.state,deskObserved:!pendingOrder,deskOperator:operator},'',url);
        const streamQuery = strategyQuery(new URLSearchParams({source:el('source').value,page:String(page),search:el('search').value,sort:el('sort').value,view:listView}));
        if(el('source').value==='prepared'&&reviewKey)streamQuery.set('preparationKey',reviewKey);
        const prepared=el('source').value==='prepared'?source:null;
        el('prepared-source').hidden=!prepared;
        if(prepared)text('prepared-source',prepared.description+' · '+(Date.parse(prepared.expiresAtUtc)<=Date.now()?'Evidence expired; saved list for inspection.':'Advisory list; no entry authorization.'));
        stream=new EventSource('/api/desk/stream?'+streamQuery);
        // The stream offers a one-use live-quote capability for exactly the stocks it resolved.
        stream.addEventListener('view',event=>onQuoteView(JSON.parse(event.data),version));
        stream.addEventListener('snapshot',event=>{
            if(version!==generation)return;
            snapshot=JSON.parse(event.data);connected=true;
            for(const row of snapshot.rows)mergeLiveQuote(row);
            updateHealth();
            text('session',({Regular:'Regular market',RegularMarket:'Regular market',Premarket:'Premarket',PreMarket:'Premarket',Postmarket:'Postmarket',PostMarket:'Postmarket',AfterHours:'After hours',Overnight:'Overnight',ClosedWeekend:'Market closed',Closed:'Market closed'})[snapshot.session]||snapshot.session.replace(/([a-z])([A-Z])/g,'$1 $2'));
            const warnings=[];
            if(snapshot.selection.error)warnings.push(snapshot.selection.error);
            if(snapshot.selection.listNotice)warnings.push(snapshot.selection.listNotice);
            page=snapshot.selection.page||0;
            const pageCount=snapshot.selection.pageCount||1;
            text('page',`Page ${page+1} of ${pageCount}`);
            el('pagination').hidden=pageCount<=1;
            el('prev').disabled=page===0;el('next').disabled=page+1>=pageCount;
            if(!snapshot.account.available)warnings.push(snapshot.account.detail);
            text('warning',warnings.join(' '));el('warning').hidden=!warnings.length;
            renderStatusLine('macro-posture',snapshot.macroPosture);renderStatusLine('automatic-buyer',snapshot.automaticBuyer);renderStatusLine('morning-status',snapshot.morning);
            text('description',snapshot.selection.source.description);
            renderListStatus(snapshot);
            const sorted=snapshot.selection.sortedAtUtc;
            el('sort-again').hidden=!sorted;
            if(sorted)el('sort-again').textContent='↻ '+new Date(sorted).toLocaleTimeString([],{hour:'2-digit',minute:'2-digit'});
            if(sorted)el('sort-again').title='Sorted '+when(sorted)+'. Stocks stay on their page until you sort again.';
            if(selected&&!snapshot.rows.some(x=>x.membership.symbol===selected)) selected=null;
            applyCurrentAssessments();
            const returned=restore;
            if(returned&&!snapshot.selection.error){restoreDeskSelection(returned);restore=null;}
            // Apply pending deep-link order selection before fallback auto-select so we never render the wrong symbol first.
            let openPendingSide=null;
            if(pendingOrder&&snapshot.rows.some(x=>x.membership.symbol===pendingOrder.symbol)){
                selected=pendingOrder.symbol;newsForAll=false;openPendingSide=pendingOrder.side;pendingOrder=null;
                const consumed=new URL(location.href);
                consumed.searchParams.delete('order');
                history.replaceState({...history.state,deskObserved:true,deskOperator:operator},'',consumed);
            }
            render();observeCurrentStrategy(version);
            void window.TradingFlowPredictions.load(snapshot.rows.map(x=>x.membership.symbol));
            window.TradingFlowBadNews.watch(snapshot.rows);
            if(returned&&!restore)restoreDeskScroll(returned,version);
            if(openPendingSide){openOrder(openPendingSide);}
        });
        const unavailable=()=>{if(version!==generation)return;connected=false;el('retry').hidden=false;text('connection','Disconnected · reconnecting; displayed observations may be stale');if(!snapshot){el('empty').querySelector('strong').textContent='Market view unavailable';el('empty').querySelector('p').textContent='Check your connection or select another source. Reconnecting automatically.';}ageRows();renderFocus();};
        stream.onerror=unavailable;stream.addEventListener('unavailable',unavailable);
    }
    // Say when the Finviz list was saved, how many of its stocks have prices loaded, and link to the same filters on Finviz.
    function renderListStatus(view){
        const saved=view.selection.screenedAtUtc,prices=view.prices,link=view.selection.source.finvizUrl;
        const waiting=prices?.notReady||[],missing=prices?prices.total-prices.ready:0;
        text('list-saved',saved?'Finviz list saved '+when(saved):'');
        text('list-prices',prices?`Prices ready: ${prices.ready} of ${prices.total}`+(waiting.length?` · not ready: ${waiting.slice(0,8).map(x=>x.symbol).join(', ')}${missing>8?' and '+(missing-8)+' more':''}`:''):'');
        el('list-prices').title=waiting.map(x=>x.symbol+': '+x.detail).join('\n');
        el('list-link').hidden=!link;if(link)el('list-link').href=link;else el('list-link').removeAttribute('href');
        el('list-status').hidden=!saved&&!prices&&!link;
    }
    window.addEventListener('tradingflow:predictions-changed',render);
    window.addEventListener('tradingflow:bad-news-changed',render);
    function patchRow(row){const node=rowNodes.get(row.membership.symbol);if(node){updateStockRow(node,row);ageStockRow(node,row);}}
    // Keep API errors and durable progress explicit; all decision calculations stay on the server.
    async function assessmentApi(path, body) {
        const response=await window.tradingFlowFetch('/api/v1/desk/strategy-assessments'+path,body===undefined?{}:{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body)});
        if(!response.ok){let message;try{message=(await response.json()).message;}catch{}throw new Error(message||'Strategy data collection failed. Retry or sign in again.');}
        return response.json();
    }
    // Cancels only this page's accepted observational work; no order cancellation is involved.
    function cancelAssessment(id){return assessmentApi('/'+encodeURIComponent(id)+'/cancel',{});}
    // An empty picker never selects the first catalog item implicitly.
    function selectedStrategyChoice(){return el('strategy').value===''?null:strategyChoices[Number(el('strategy').value)];}
    // Starts once per explicit strategy/source/page selection, then polls the existing durable job with quote updates.
    async function observeCurrentStrategy(version) {
        const choice=selectedStrategyChoice();
        const sourceKey=el('source').value;
        const prepared=sourceKey==='prepared';
        const predictorList=sourceKey.startsWith('mp:');
        const listNote=catalog.find(x=>x.key===sourceKey)?.noStrategyCheck;
        const current=choice&&!choice.candidateRunId&&!prepared&&!predictorList&&!listNote;
        if(prepared&&choice&&!choice.candidateRunId)
            text('strategy-status','Select a recorded run to review strategy checks for this frozen list.');
        if(predictorList&&choice&&!choice.candidateRunId)
            text('strategy-status','Market Predictor shortlists are research lists. Follow a stock into one of your groups, or select a stock group or saved screen, to run strategy checks.');
        if(listNote&&choice&&!choice.candidateRunId)text('strategy-status',listNote);
        el('strategy-refresh').hidden=!current;el('strategy-cancel').hidden=!current||!currentJob||!['queued','running'].includes(currentJob.status);
        if(!current||restoredView||!snapshot?.rows.length||currentSubmitting)return;
        const symbols=snapshot.rows.map(row=>row.membership.symbol).sort();
        const signature=JSON.stringify({source:el('source').value,strategy:choice.strategy,symbols});
        currentSubmitting=true;
        // The page now holds other stocks, so the checks of the earlier ones are no longer needed.
        if(currentSignature&&currentSignature!==signature&&currentJob&&['queued','running'].includes(currentJob.status)){
            cancelAssessment(currentJob.jobId).catch(()=>{});assessmentSubmissions.delete(currentSignature);
        }
        try {
            currentSignature=signature;
            let submission=assessmentSubmissions.get(signature);
            if(!submission){
                submission={request:{contractVersion:'1.0',idempotencyKey:crypto.randomUUID(),strategy:choice.strategy,source:el('source').value,symbols},job:null};
                assessmentSubmissions.set(signature,submission);
            }
            // Keep the request before sending it: an uncertain response retries this same owner-scoped key.
            const job=!submission.job?await assessmentApi('',submission.request):
                ['queued','running'].includes(submission.job.status)?await assessmentApi('/'+encodeURIComponent(submission.job.jobId)):submission.job;
            if(JSON.stringify(job.strategy)!==JSON.stringify(choice.strategy))throw new Error('The strategy response does not match the selection.');
            submission.job=job;
            if(version!==generation){if(job&&['queued','running'].includes(job.status))cancelAssessment(job.jobId).catch(()=>{});return;}
            currentFailure='';currentJob=job;currentStocks=new Map((job.result?.stocks||[]).map(stock=>[stock.symbol,stock]));
            text('strategy-status',choice.name+' · v'+choice.strategy.semanticVersion+' · '+job.status+' · '+job.detail);
            el('strategy-status').title=`${choice.strategy.strategyId} · v${choice.strategy.semanticVersion} · SHA-256 ${choice.strategy.contentSha256} · Profile ${job.profileSha256}`;
            el('strategy-refresh').disabled=['queued','running'].includes(job.status);
            el('strategy-cancel').hidden=!['queued','running'].includes(job.status);
            applyCurrentAssessments();render();
        }catch(error){if(version===generation){currentFailure=error.message;text('strategy-status',error.message);currentStocks=new Map();el('strategy-refresh').disabled=false;applyCurrentAssessments();render();}}
        finally{if(version===generation)currentSubmitting=false;}
    }
    // Associate results only with their exact stock and selected strategy; expiry is checked against the displayed clock.
    function applyCurrentAssessments(){
        const choice=selectedStrategyChoice();
        if(!choice||choice.candidateRunId||!snapshot||restoredView)return;
        snapshot.rows=snapshot.rows.map(row=>{
            const result=currentStocks.get(row.membership.symbol);
            const assessment=result?{...result,expired:result.expired||!!result.expiresAtUtc&&Date.parse(result.expiresAtUtc)<=Date.now()}:
                {symbol:row.membership.symbol,strategy:choice.strategy,state:currentFailure?'failed':currentJob?.status||'pending',detail:currentFailure||currentJob?.detail||'Waiting for strategy data collection.',checks:[]};
            return {...row,strategyAssessment:assessment};
        });
    }
    // Where the quote came from and how old it is. The server already picks the newest quote across
    // SIP (pre-market, regular, after hours) and Alpaca's overnight feed. Only an authoritative
    // closed session explains market closure; unknown sessions continue to show quote age.
    // "Live" means this quote arrived on the open quote socket; a snapshot quote says "Snapshot" even in the regular session.
    function quoteAge(row) {
        const stamp=row.quote?.timestamp;if(!stamp)return 'No quote';
        const streaming=isStreaming(row);
        if(!connected&&!streaming)return 'Disconnected';
        const seconds=Math.floor((Date.now()-Date.parse(stamp))/1000);
        if(!Number.isFinite(seconds))return 'No quote';
        if(seconds < -5)return 'Clock mismatch';
        const age=seconds<60?Math.max(seconds,0)+'s':seconds<3600?Math.floor(seconds/60)+'m':Math.floor(seconds/3600)+'h';
        const session=String(snapshot?.session||'').toLowerCase();
        if(['closed','closedweekend','closed_weekend'].includes(session))return 'Market closed';
        const label=row.quote.feed==='overnight'?'Overnight':session.startsWith('pre')?'Pre-market':session.startsWith('post')||session==='afterhours'?'After hours':streaming?'Live':row.quote.source==='socket'?'Stream stopped':'Snapshot';
        if(seconds<=120)return label+' · '+age;
        return 'Delayed · '+age+' ago';
    }
    // A user can open review for either side. The ticket owns eligibility and submission checks.
    function openOrder(side,trigger){
        const row=snapshot?.rows.find(item=>item.membership.symbol===selected);
        const label=(side==='buy'?'Buy ':'Sell ')+(selected||'');
        if(row)openOrderUrl(orderReviewUrl(row,side),label,trigger);
    }
    // Desk observations explain possible restrictions without blocking the shared review ticket.
    function orderRestrictionHint(row,side){
        if(!row)return 'Select a stock before reviewing an order.';
        const restriction=runtimeRestriction(side);
        if(restriction)return restriction;
        if(side==='buy'){
            if(!row.membership.wishlists.length)return 'Follow this stock in a stock group before buying. Screener membership does not authorize an order.';
            if(!isAdministrator&&!(isSignal(row)&&row.strategyAssessment?.candidateId&&row.strategyAssessment?.candidateRunId))
                return 'No executable strategy signal for this stock. Start a paper strategy run under Strategy runs to get entry signals.';
        }else{
            if(!connected)return 'Selling is unavailable while disconnected. Reconnect to refresh the account.';
            if(!row.holdingsKnown||!snapshot.account.available)return 'Selling is unavailable because holdings could not be read. Refresh the account and retry.';
            const accountTime=Date.parse(snapshot.account.readAtUtc);
            if(!Number.isFinite(accountTime)||Date.now()-accountTime>=30000)return 'Selling is unavailable because the account snapshot is stale. Refresh the account and retry.';
            if(!(row.holding?.quantity>0))return 'No held shares are available to sell for this stock.';
            if(!Number.isInteger(row.holding.quantity))return 'This holding has fractional shares. Whole-share order review is required on this Desk.';
        }
        const price=side==='buy'?row.quote?.askPrice:row.quote?.bidPrice;
        return price>0?'':'The '+(side==='buy'?'ask':'bid')+' quote is unavailable. Refresh market observations before reviewing an order.';
    }
    // Entry restrictions cannot disable independently authorized exits.
    function runtimeRestriction(side){
        const current=window.tradingFlowWorkspaceStatus;
        if(!current)return 'Trading status is being read. Order submission is unavailable.';
        return (side==='buy'?current.openingRestriction:current.exitRestriction)||'';
    }
    // Keep candidate IDs and exact strategy-run context in the existing workflow URL.
    function openOrderUrl(href,title,trigger){
        window.tradingFlowOrderPopup.open(href,title,trigger);
    }
    // Strategy-run cards use the same retained popup as the stock's Buy and Sell actions.
    document.getElementById('watch-runs')?.addEventListener('click',event=>{
        const link=event.target.closest('a[href^="/OrderTicket"]');if(!link)return;
        event.preventDefault();
        const reason=runtimeRestriction('buy');
        if(reason){window.tradingFlowOrderPopup.unavailable(reason,'Strategy entry',link);return;}
        openOrderUrl(link.getAttribute('href'),link.textContent.trim()||'Strategy entry',link);
    });
    // View switch: all stocks, signals ready for entry, held positions, or stocks the strategy rejected.
    let view='all';
    let pendingOrder=explicit&&['buy','sell'].includes(incoming.get('order'))&&incoming.get('search')
        ?{symbol:incoming.get('search').toUpperCase(),side:incoming.get('order')}:null;
    // Match the restored view to an existing tab and keep its keyboard state synchronized.
    function setView(name){
        const buttons=[...document.querySelectorAll('[data-view]')];
        view=buttons.some(button=>button.dataset.view===name)?name:'all';
        for(const button of buttons)button.setAttribute('aria-pressed',String(button.dataset.view===view));
    }
    for(const button of document.querySelectorAll('[data-view]'))button.onclick=()=>{setView(button.dataset.view);render();};
    function isSignal(row){const a=row.strategyAssessment;return !!a&&['recorded','evaluated'].includes(a.state)&&!a.expired&&a.checks.length>0&&a.checks.every(c=>c.passed);}
    function isRejected(row){const a=row.strategyAssessment;return !!a&&['recorded','evaluated'].includes(a.state)&&a.checks.some(c=>!c.passed);}
    // The Signals view also lists the nightly checks' signals. Order buttons keep asking isSignal, which only the chosen strategy's own check answers.
    const showsSignal=row=>isSignal(row)||(row.signals??[]).some(signal=>['signal','waiting'].includes(signal.state));
    const inView=row=>view==='signals'?showsSignal(row):view==='held'?!!row.holding:view==='rejected'?isRejected(row):true;
    // Apply the same visible stock-name filter when rendering and restoring a selection.
    const matchesSearch=(row,filter)=>(row.membership.symbol+' '+(row.membership.name||'')).toUpperCase().includes(filter);
    for(const side of ['buy','sell'])el(side).addEventListener('click',event=>{event.preventDefault();openOrder(side,event.currentTarget);});
    function tone(node, value) {node.classList.toggle('watch-gain',value>0);node.classList.toggle('watch-loss',value<0);}
    // Render server-provided facts and recorded checks without introducing client-side strategy thresholds.
    function render() {
        if(!snapshot)return;
        const filter=el('search').value.toUpperCase().trim();
        for(const [name,test] of [['signals',showsSignal],['held',r=>!!r.holding],['rejected',isRejected]]){const count=document.querySelector('[data-view-count="'+name+'"]');if(count)count.textContent=String(snapshot.rows.filter(test).length);}
        // The server sorts the whole list, held stocks first; the page keeps that order.
        const rows=snapshot.rows.filter(row=>inView(row)&&matchesSearch(row,filter));
        // Auto-select the first visible sorted row only when nothing visible is selected yet, avoiding hidden-row selection.
        if((!selected||!rows.some(row=>row.membership.symbol===selected))&&rows.length>0){selected=rows[0].membership.symbol;}
        else if(!rows.length){selected=null;}
        text('count',`${snapshot.selection.matchedCount??snapshot.selection.totalCount} stocks · ${rows.length} on this page`);
        const visible=new Set(rows.map(x=>x.membership.symbol));
        for(const [symbol,node]of rowNodes)if(!visible.has(symbol)){node.remove();rowNodes.delete(symbol);}
        for(const row of rows){
            const symbol=row.membership.symbol;
            if(!rowNodes.has(symbol))rowNodes.set(symbol,createStockRow(symbol));
            updateStockRow(rowNodes.get(symbol),row);
        }
        // Move only rows whose position changed, preserving keyboard focus during price updates.
        rows.forEach((row,index)=>{const node=rowNodes.get(row.membership.symbol),at=el('rows').children[index];if(at!==node)el('rows').insertBefore(node,at||null);});
        el('empty').hidden=rows.length>0;
        if(!rows.length){el('empty').querySelector('strong').textContent=snapshot.selection.error?'Screen unavailable':filter?'No matching stocks':'No stocks in this view';el('empty').querySelector('p').textContent=snapshot.selection.error?'The failed screen is not being shown as a successful empty result.':filter?'Try a different symbol or clear the search.':'Add stocks to a stock group or select a screener to discover stocks.';}
        renderChangeHeader();renderFocus();renderNews();ageRows();updateHealth();
    }
    // Builds one stock row: symbol, current price with its change, daily indicators, strategy status, RVOL/ATR, Sell and Buy.
    // The same Sell and Buy stay in the chart header for the selected stock; news is in the right column.
    function createStockRow(symbol){
        const row=document.createElement('tr');
        row.dataset.symbol=symbol;
        row.innerHTML=`<td class="watch-col-stock"><button type="button" class="watch-symbol-button"></button><span class="watch-guardrails" aria-label="Market Predictor guardrails"></span><span class="watch-row-foot"><span class="watch-list-tags" aria-label="Lists"></span><span class="watch-signals" aria-label="Strategy signals"></span><span class="watch-bad-news" aria-label="Bad news, display only"></span><span class="watch-predictions" aria-label="Market Predictor predictions, display only"></span></span></td>
            <td class="watch-col-price watch-row-price"><strong></strong> <span class="watch-day-change"></span><small class="watch-price-kind" hidden></small></td>
            <td class="watch-col-trend watch-row-trend"></td>
            <td class="watch-col-strategy watch-row-strategy"><strong></strong><small></small></td>
            <td class="watch-col-rvol num watch-rvol"><strong></strong><small></small></td>
            <td class="watch-col-trade"><button type="button" class="watch-row-trade" data-row-side="sell">Sell<b>—</b></button><button type="button" class="watch-row-trade" data-row-side="buy">Buy<b>—</b></button></td>`;
        const stock=row.querySelector('.watch-symbol-button');
        stock.textContent=symbol;
        row.addEventListener('click',event=>{
            const button=event.target.closest('[data-row-side]');
            if(button)openRowOrder(symbol,button.dataset.rowSide,button);
            else selectStock(symbol,true);
        });
        return row;
    }
    // Selects the row's stock and opens the existing order ticket for one side; without a quote it says why instead.
    // It never sends an order: the ticket keeps every check.
    function openRowOrder(symbol,side,button){
        selectStock(symbol,false);
        const row=snapshot?.rows.find(item=>item.membership.symbol===symbol);
        if(!row)return;
        const price=side==='buy'?row.quote?.askPrice:row.quote?.bidPrice;
        if(price>0)openOrder(side,button);
        else window.tradingFlowOrderPopup.unavailable(orderRestrictionHint(row,side),(side==='buy'?'Buy ':'Sell ')+symbol,button);
    }
    // Writes the bid on Sell and the ask on Buy; the tooltip names the price, its age and any current restriction.
    function updateTradeButtons(node,row,stale){
        for(const button of node.querySelectorAll('[data-row-side]')){
            const side=button.dataset.rowSide, price=side==='buy'?row.quote?.askPrice:row.quote?.bidPrice;
            const quoted=price>0, name=(side==='buy'?'Buy ':'Sell ')+row.membership.symbol;
            const amount=quoted?money(price):'no current quote', label=name+' at '+(side==='buy'?'ask ':'bid ')+amount;
            const shown=quoted?tradePrice.format(price):'—', amountNode=button.querySelector('b');
            if(amountNode.textContent!==shown)amountNode.textContent=shown;
            button.dataset.quoted=String(quoted);
            button.dataset.stale=String(stale);
            // Unchanged texts are left alone, so an open tooltip does not flicker every second.
            const title=[label,quoteAge(row),orderRestrictionHint(row,side)].filter(Boolean).join(' · ');
            if(button.title!==title)button.title=title;
            if(button.getAttribute('aria-label')!==label)button.setAttribute('aria-label',label);
        }
    }
    // Keep the whole workspace in view on desktop and focus the selected stock after explicit navigation.
    function selectStock(symbol,focus){
        selected=symbol;newsForAll=false;render();
        if(!focus)return;
        const heading=el('symbol');
        heading.tabIndex=-1;
        heading.focus({preventScroll:true});
        const target=matchMedia('(min-width:1151px)').matches?desk.querySelector('.watch-grid'):el('detail');
        target.scrollIntoView({block:'nearest'});
    }
    // Update the stable row with current evidence and its reviewed order actions.
    function updateStockRow(node,row){
        const symbol=row.membership.symbol, strategy=node.querySelector('.watch-row-strategy');
        const stock=node.querySelector('.watch-symbol-button');
        const lists=row.membership.wishlists.map(x=>x.name).join(', ');
        stock.title=[row.membership.name,lists||'Screener discovery'].filter(Boolean).join(' · ');
        const tags=node.querySelector('.watch-list-tags'), tagText=(row.membership.tags||[]).join(' · ');
        if(tags.textContent!==tagText)tags.textContent=tagText;
        tags.hidden=!tagText;
        node.dataset.selected=String(symbol===selected);
        stock.setAttribute('aria-pressed',String(symbol===selected));
        node.querySelector('.watch-row-price strong').textContent=money(shownPrice(row));
        const kind=node.querySelector('.watch-price-kind');kind.hidden=!usesLastTrade(row);kind.textContent=lastTradeLabel(row);
        const dayChange=formatRowDayChange(row), dayNode=node.querySelector('.watch-day-change');
        if(dayNode){dayNode.textContent=dayChange.text;dayNode.title=dayChange.title;tone(dayNode,dayChange.value);}
        const outcome=signalOutcome(row);
        strategy.dataset.tone=outcome.tone;
        strategy.querySelector('strong').textContent=outcome.text;
        strategy.querySelector('small').textContent=row.strategyAssessment?signalReason(row):'';
        strategy.title=signalReason(row);
        if(snapshot.morning)renderMorningCells(node,row);
        else{renderDailyCells(node,row);renderTrendCell(node,row);}
        renderGuardrailBadges(node,row);
        window.TradingFlowPredictions.renderBadges(node.querySelector('.watch-predictions'),window.TradingFlowPredictions.get(symbol));
        window.TradingFlowPredictions.renderBadges(node.querySelector('.watch-signals'),window.TradingFlowSignals.badges(row));
        window.TradingFlowPredictions.renderBadges(node.querySelector('.watch-bad-news'),window.TradingFlowBadNews.get(symbol));
    }
    // Shows Market Predictor's server-written guardrail badges (action, landmines, DTC, ATR%) for one row.
    // Labels, tones and explanations come from the server; nothing here decides or blocks an order.
    function renderGuardrailBadges(node,row){
        const host=node.querySelector('.watch-guardrails');if(!host)return;
        const badges=row.guardrail?.badges||[];
        const signature=JSON.stringify(badges);
        if(host.dataset.signature===signature)return;
        host.dataset.signature=signature;
        host.replaceChildren(...badges.map(badge=>{
            const chip=document.createElement('span');
            chip.className='watch-guardrail-badge';chip.dataset.tone=badge.tone||'muted';chip.dataset.code=badge.code||'';
            chip.textContent=badge.label;chip.title=badge.detail||'';
            return chip;
        }));
        host.hidden=!badges.length;
    }
    // Writes one server-made status line (label, tone, detail); it stays hidden when the server sends none.
    function renderStatusLine(name,posture){
        const node=el(name);if(!node)return;
        if(!posture){node.hidden=true;node.textContent='';return;}
        node.textContent=posture.label+' · '+posture.detail;
        node.dataset.tone=posture.tone||'muted';
        node.hidden=false;
    }
    // Shows one server check with the server's own sentence; an older record without one shows its readable code.
    function humanizeCheck(check) {
        const passed = Boolean(check?.passed);
        const code = String((!passed && check?.rejectionCode) || check?.gateName || 'strategy check')
            .replace(/^(strategy|regime|eligibility):/i, '').replace(/[_-]+/g, ' ').replace(/\s+/g, ' ').trim();
        const label = check?.explanation || code.charAt(0).toUpperCase() + code.slice(1);
        return { passed, glyph: passed ? '✓' : '✕', label };
    }

    // Summarize only checks actually recorded by the shared engine; missing and expired evidence stays explicit.
    function observationLabel(row){const assessment=row.strategyAssessment;if(!assessment)return 'Select a strategy';if(assessment.state==='missing')return 'Missing strategy data';if(!['recorded','evaluated'].includes(assessment.state))return assessment.state==='failed'?'Evaluation failed':assessment.state==='cancelled'?'Evaluation cancelled':'Collecting strategy data';return assessment.expired?'Evaluation expired':assessment.checks.some(check=>!check.passed)?'Strategy conditions failed':'Evaluated checks passed';}
    // Classifies one stock's strategy assessment into a concise single-line glyph status (✓ Ready / ◐ Near / ✕ Gate) and tone.
    function signalOutcome(row){
        const a=row.strategyAssessment;
        if(!a)return {text:'—',tone:'muted'};
        if(!['recorded','evaluated'].includes(a.state)){
            if(a.state==='missing')return {text:'— No data',tone:'muted'};
            if(a.state==='failed')return {text:'✕ Failed',tone:'bad'};
            if(a.state==='cancelled')return {text:'— Cancelled',tone:'muted'};
            return {text:'◐ Warming',tone:'warn'};
        }
        if(a.expired)return {text:'◐ Expired',tone:'warn'};
        const checks=a.checks||[];
        if(checks.length>0&&checks.every(c=>c.passed))return {text:'✓ Ready',tone:'good'};
        const failed=checks.filter(c=>!c.passed);
        const hardGate=/(regime|vix|universe|market_state_not_warm|candidate_expired|candidate_not_persisted|earnings_blackout|insufficient_history|listing_exchange|sector_not_in_top)/i;
        const passedAdmission=checks.some(c=>c.passed&&(c.gateName==='strategy:strategy_admission_satisfied'||c.gateName==='strategy:market_regime_on'));
        if(passedAdmission&&failed.length>0&&failed.every(c=>!hardGate.test((c.gateName||'')+' '+(c.rejectionCode||''))))
            return {text:'◐ Near',tone:'warn'};
        return {text:'✕ Gate',tone:'bad'};
    }
    function signalReason(row){const a=row.strategyAssessment;if(!a)return 'Choose a strategy at the top';const failed=a.checks?.find(c=>!c.passed);return failed?humanizeCheck(failed).label:a.detail||'';}
    // The mark under a price that is not the middle of bid and ask, with its New York time, because such a trade can be old.
    function lastTradeLabel(row){return row.lastTrade?'last trade '+shortTime(row.lastTrade.tradedAtUtc):'no last trade';}
    // Names the shown price: the bid/ask midpoint, which can stay unchanged while trades print, or the last trade when those two are far apart.
    function priceKind(row){return usesLastTrade(row)?'Last trade '+(row.lastTrade?money(row.lastTrade.price)+' at '+when(row.lastTrade.tradedAtUtc):'not known')+', because bid and ask are more than 1% apart':'Bid/ask midpoint, not last trade';}
    function spreadDetail(row){const bid=row.quote?.bidPrice,ask=row.quote?.askPrice;return priceKind(row)+' · bid '+money(bid)+' · ask '+money(ask)+(ask>0&&bid>0?' · spread '+number((ask-bid)/((ask+bid)/2)*100)+'%':'')+' · '+(row.quote?.feed==='overnight'?'overnight feed':'SIP')+' · '+quoteAge(row);}
    // Keep the page connection, the quote socket, Alpaca's subscription replies and quote age as separate facts.
    function updateHealth(){
        if(!snapshot||!connected)return;
        const rows=snapshot.rows.length;
        const current=snapshot.rows.filter(r=>r.quote?.timestamp&&Date.now()-Date.parse(r.quote.timestamp)<=20000&&Date.parse(r.quote.timestamp)<=Date.now()+5000).length;
        const available=snapshot.rows.filter(r=>r.quote?.timestamp).length;
        text('connection',rows?`${current}/${rows} current quotes · ${rows-available} unavailable · ${quoteSocketSummary()}`:'Connected · no stocks in this view');
    }
    // Use an exact paper candidate when one is present and pass only observed symbol, group and price otherwise.
    function orderReviewUrl(row,side){
        const a=row.strategyAssessment;
        if(side==='buy'&&isSignal(row)&&a.candidateId&&a.candidateRunId)
            return '/OrderTicket?'+new URLSearchParams({candidateId:a.candidateId,runId:a.candidateRunId,env:'paper'});
        const query=new URLSearchParams({ticker:row.membership.symbol,side,env:'paper'});
        if(row.membership.wishlists.length)query.set('wishlistId',row.membership.wishlists[0].id);
        const price=side==='buy'?row.quote?.askPrice:row.quote?.bidPrice;if(price>0)query.set('limitPrice',price);
        return '/OrderTicket?'+query;
    }
    // Keep compact Buy/Sell labels in the chart header and place ask/bid price, override context, and restriction hints in title.
    function reviewLink(side,reason,row,help){
        const link=el(side);
        if(!link)return;
        const a=row.strategyAssessment;
        const price=side==='buy'?row.quote?.askPrice:row.quote?.bidPrice;
        const buyAction=isSignal(row)&&a.candidateId&&a.candidateRunId?'Buy signal':isAdministrator?'Override buy':'Buy';
        link.textContent=side==='buy'?'Buy':'Sell';
        link.href=orderReviewUrl(row,side);
        const priceText=price>0?(side==='buy'?'Ask '+money(price):'Bid '+money(price)):'';
        const sideNote=side==='buy'?'Buy shows the ask.':'Sell shows the bid.';
        link.title=[side==='buy'?buyAction:'Sell',priceText,sideNote,reason].filter(Boolean).join(' · ');
        if(reason)link.setAttribute('aria-describedby',help);else link.removeAttribute('aria-describedby');
    }
    // Keep quote/account rendering separate from the selected strategy's recorded evidence.
    function renderFocus(){
        const row=snapshot?.rows.find(x=>x.membership.symbol===selected);
        el('focus-content').hidden=!row;
        if(el('focus-info'))el('focus-info').hidden=!row;
        if(el('focus-trade'))el('focus-trade').hidden=!row;
        if(el('focus-controls'))el('focus-controls').hidden=!row;
        if(el('inspector-body'))el('inspector-body').hidden=!row;
        if(el('inspector-empty'))el('inspector-empty').hidden=Boolean(row);
        syncChart(row?.membership.symbol ?? null);
        syncChartLiveQuote(row ?? null, Boolean(row && isStreaming(row)), snapshot?.session || '');
        void syncChartTradePlan(row ?? null);
        if(!row){text('symbol','Choose a stock');text('name','Select a row to see its price, holding and news.');text('mid','—');text('prev-close','');updateFocusInfoTooltip(null);return;}
        text('symbol',row.membership.symbol);text('name',row.membership.name||row.membership.wishlists.map(x=>x.name).join(' · ')||'Finviz discovery');
        const dayChange=formatRowDayChange(row);
        text('mid',money(shownPrice(row)));
        text('prev-close',[dayChange.text==='—'?'':dayChange.text,usesLastTrade(row)?lastTradeLabel(row):''].filter(Boolean).join(' · '));
        if(el('prev-close')){
            el('prev-close').title=dayChange.title;
            tone(el('prev-close'),dayChange.value);
        }
        text('quote-detail',priceKind(row)+' · quote '+quoteAge(row)+' · bid '+money(row.quote?.bidPrice)+' · ask '+money(row.quote?.askPrice));
        el('quote-detail').title='Provider time '+when(row.quote?.timestamp)+(row.quote?.receivedAtUtc?' · received '+when(row.quote.receivedAtUtc):'')+' · '+(row.quote?.feed==='overnight'?'overnight feed':'SIP');
        updateFocusInfoTooltip(row);
        const buyReason=orderRestrictionHint(row,'buy'),sellReason=orderRestrictionHint(row,'sell');
        reviewLink('buy',buyReason,row,'watch-order-help');
        reviewLink('sell',sellReason,row,sellReason===buyReason?'watch-order-help':'watch-exit-help');
        // Restriction reasons (for example "trading is paused") stay in the Buy/Sell tooltips; the hidden text keeps
        // them available to screen readers through aria-describedby without another visible paragraph.
        text('order-help',buyReason);text('exit-help',sellReason);
        const accountStale=!connected||Date.now()-Date.parse(snapshot.account.readAtUtc)>=30000;
        // Holding appears only for a held stock or when holdings could not be read; flat positions stay collapsed.
        el('holding-block').hidden=!row.holding&&row.holdingsKnown;
        text('quantity',accountStale?'Stale snapshot':row.holdingsKnown?row.holding?number(row.holding.quantity):'Not held':'Unknown');
        text('entry',money(row.holding?.averageEntry));text('value',money(row.holding?.marketValue));text('pl',money(row.holding?.unrealizedPl));tone(el('pl'),row.holding?.unrealizedPl);
        el('holding-block').title=(accountStale?'Stale: last observed values. ':'')+snapshot.account.detail+' · cost basis '+money(row.holding?.costBasis)+' · '+when(snapshot.account.readAtUtc);
        const technical=dailyTechnical(row), techDetail=dailyTechnicalDetail(row);
        renderStudyPills(row);
        renderAtrPill(technical?.atr,techDetail);
        renderVolatilityPill(row);
        text('sma10',money(technical?.sma10));text('tech-time',techDetail);
        text('rsi',number(technical?.rsi));text('ema',money(technical?.ema20)+' / '+money(technical?.ema50));text('ema200',money(technical?.ema200));
        const relativeVolume=technical?.relativeVolume;
        text('rvol',Number.isFinite(relativeVolume)&&relativeVolume>=0?number(relativeVolume):'—');
        // The Why / why not block appears only once a strategy is selected; without one it would only ask for a choice.
        el('strategy-block').hidden=!selectedStrategyChoice();text('observation',observationLabel(row));renderStrategyChecks(row);
        window.TradingFlowPredictions.renderLines(el('predictions'),row.membership.symbol);
        el('predictions-block').hidden=!el('predictions').childElementCount;
        window.TradingFlowSignals.renderRules(el('signals'),row.signals,row.membership.symbol);
        el('signals-block').hidden=!row.signals?.length;
        window.TradingFlowPredictions.showLines(el('bad-news'),window.TradingFlowBadNews.get(row.membership.symbol)?.lines??[]);
        el('bad-news-block').hidden=!el('bad-news').childElementCount;
        const techBlock=el('technicals-block');if(techBlock)techBlock.title=techDetail;
    }
    // Display original rule names, outcomes and inputs; unvisited rules are never inferred to have passed.
    function renderStrategyChecks(row) {
        const assessment = row.strategyAssessment;
        const signature = JSON.stringify(assessment || null);
        if (signature === strategyCheckSignature) return;
        strategyCheckSignature = signature;
        el('strategy-checks').replaceChildren();
        if (!assessment) {
            const prompt = document.createElement('p');
            prompt.className = 'watch-fine';
            prompt.textContent = 'Strategy checks for this stock have not been collected yet. Use Refresh in the toolbar.';
            el('strategy-checks').append(prompt);
            el('strategy-block').title = '';
            return;
        }
        // The evaluation's identity and timing stay available on hover rather than as another paragraph.
        el('strategy-block').title = assessment.strategy.strategyId + ' · ' + assessment.strategy.semanticVersion + ' · ' + assessment.detail +
            (assessment.evaluatedAtUtc ? ' · Evaluated ' + when(assessment.evaluatedAtUtc) : '') +
            (assessment.latestCompletedCandleAtUtc ? ' · Completed candle ' + when(assessment.latestCompletedCandleAtUtc) : '');
        for (const check of assessment.checks) {
            const human = humanizeCheck(check);
            const entry = document.createElement('details');
            entry.className = 'watch-strategy-check-item';
            entry.dataset.passed = String(human.passed);
            const title = document.createElement('summary');
            title.className = 'watch-strategy-check-summary';
            const pill = document.createElement('span');
            pill.className = 'watch-check-pill';
            pill.dataset.passed = String(human.passed);
            pill.textContent = human.glyph + ' ' + (human.passed ? 'Pass' : 'Fail');
            const label = document.createElement('span');
            label.className = 'watch-check-label';
            label.textContent = human.label;
            title.append(pill, label);
            entry.append(title);
            const canonical = document.createElement('p');
            canonical.className = 'watch-fine watch-check-canonical';
            const gateCode = document.createElement('code');
            gateCode.textContent = check.gateName;
            canonical.append(gateCode);
            if (check.rejectionCode) {
                canonical.append(' · ');
                const rejectCode = document.createElement('code');
                rejectCode.textContent = check.rejectionCode;
                canonical.append(rejectCode);
            }
            entry.append(canonical);
            const values = document.createElement('pre');
            values.textContent = JSON.stringify(check.inputs, null, 2);
            entry.append(values);
            el('strategy-checks').append(entry);
        }
    }
    // Separate provider attempt status from the retained stories in this view.
    function renderNews(){
        const articles=newsForAll?snapshot.news:snapshot.rows.find(x=>x.membership.symbol===selected)?.news||[];
        text('news-title',newsForAll?'News for this view':selected+' news');el('news-all').hidden=newsForAll;const status=window.tradingFlowWorkspaceStatus?.news;
        text('news-drawer-count','(' + articles.length + ')');
        const state=status?.state==='failed'?'Latest feed refresh failed. ':status?.state==='pending'?'First refresh has not completed. ':status?.state==='partial'?'Latest feed refresh was partial. ':'';
        text('news-coverage',state+snapshot.newsCoverage);
        const unavailable=!newsForAll&&snapshot.rows.find(row=>row.membership.symbol===selected)?.newsSentiment?.available===false||snapshot.newsCoverage.startsWith('News is unavailable');
        const signature=JSON.stringify([articles,unavailable]);if(signature===newsSignature)return;newsSignature=signature;el('news-list').replaceChildren();
        if(!articles.length){const p=document.createElement('p');p.className='watch-fine';p.textContent=unavailable?'Stored news could not be read. Retry when the connection recovers.':'No matched stories in the stored 72-hour window. This does not establish complete news coverage.';el('news-list').append(p);return;}
        for(const article of articles) el('news-list').append(window.TradingFlowNews.create(article,{allowGroup:false}));
    }
    // A closed market can have old prices; mark a price stale when it is over two minutes old or the stream is down.
    function ageStockRow(node,row){
        const price=node.querySelector('.watch-row-price');
        price.title=spreadDetail(row)+' · provider time '+when(row.quote?.timestamp);
        const streaming=isStreaming(row);
        const stale=(!connected&&!streaming)||Date.now()-Date.parse(row.quote?.timestamp)>120000;
        price.classList.toggle('watch-stale',usesLastTrade(row)?!connected||priceIsOld(row):stale);
        // The bid and ask on the buttons age with their quote; their tooltip names the age.
        updateTradeButtons(node,row,stale);
    }
    // Age observations without rebuilding rows or resetting the chart and focus.
    function ageRows(){
        if(!snapshot)return;
        for(const row of snapshot.rows){
            const node=rowNodes.get(row.membership.symbol);
            if(!node)continue;
            ageStockRow(node,row);
        }
    }
    // A list opened or sorted anew gets a new order; turning its pages keeps the order.
    function openList(){page=0;listView=crypto.randomUUID();connect();}
    // The last entry only makes the list longer and leaves the open list as it is.
    el('source').onchange=()=>{
        if(el('source').value===allLists){
            el('source').value=openSource;showAllLists=true;
            sources(openSource).then(()=>{el('source').value=openSource;}).catch(error=>{showAllLists=false;text('connection',error.message);});
            return;
        }
        el('search').value='';openList();
    };
    el('search').oninput=()=>{page=0;clearTimeout(searchTimer);searchTimer=setTimeout(()=>{page=0;connect();},300);};
    el('strategy').onchange=()=>connect();
    // A refresh requests new evidence explicitly; completed observations do not silently become continuous background trading jobs.
    el('strategy-refresh').onclick=()=>{
        const submission=assessmentSubmissions.get(currentSignature);
        // An explicit refresh starts new collection only after the previous attempt is known to be terminal.
        if(submission?.job&&['completed','failed','cancelled'].includes(submission.job.status))assessmentSubmissions.delete(currentSignature);
        clearChartTradePlan();
        restoredView=false;currentJob=null;currentStocks=new Map();currentSignature='';currentFailure='';applyCurrentAssessments();render();observeCurrentStrategy(generation);
    };
    el('strategy-cancel').onclick=async()=>{const version=generation,id=currentJob?.jobId;if(!id)return;try{const job=await cancelAssessment(id);if(version===generation){currentJob=job;text('strategy-status',job.detail);applyCurrentAssessments();render();}}catch(error){if(version===generation)text('strategy-status',error.message);}};
    el('prev').onclick=()=>{page=Math.max(0,page-1);connect();};el('next').onclick=()=>{page++;connect();};el('sort').onchange=openList;
    el('morning').onclick=()=>{el('sort').value=el('sort').value==='morning'?'busy':'morning';openList();};el('sort-again').onclick=openList;
    el('news-all').onclick=()=>{newsForAll=true;renderNews();};
    // Add any symbol to an own stock group; the server checks it with Alpaca and explains a refusal.
    el('add-open').onclick=()=>{el('add').hidden=false;text('add-status',el('add-list').options.length?'':'Create a stock group on the Groups page first.');el('add').elements.symbol.focus();};el('add-close').onclick=()=>{el('add').hidden=true;el('add-open').focus();};
    el('add').onsubmit=async event=>{event.preventDefault();const form=event.currentTarget,button=form.querySelector('[type=submit]');button.disabled=true;text('add-status','Checking with Alpaca…');try{const added=await api('stocks',{symbol:form.elements.symbol.value,wishlistId:el('add-list').value});text('add-status',added.message);form.elements.symbol.value='';}catch(e){text('add-status',e.message);}finally{button.disabled=false;form.elements.symbol.focus();}};
    el('import-open').onclick=()=>{el('import').hidden=false;el('import').elements.name.focus();};el('import-close').onclick=()=>{el('import').hidden=true;el('import-open').focus();};
    el('import').onsubmit=async event=>{event.preventDefault();const form=event.currentTarget,button=form.querySelector('[type=submit]');button.disabled=true;try{const saved=await api('screens',{name:form.elements.name.value,url:form.elements.url.value});await sources(saved.key);el('import').hidden=true;form.reset();openList();}catch(e){text('import-status',e.message);}finally{button.disabled=false;}};

    document.addEventListener('workspace-status-changed',()=>render());
    document.addEventListener('click',event=>{
        const link=event.target.closest('a[href]');
        if(!event.defaultPrevented&&link?.origin===location.origin&&link.pathname!==location.pathname)saveDeskReturn();
    });
    // Save the tab's view and release observations when leaving Desk.
    window.addEventListener('pagehide', () => {
        saveDeskReturn();
        clearChartTradePlan();
        stream?.close();
        stopQuoteSocket();
        generation++;
        disposeChart();
    });
    // A browser-cached page carries its old authenticated markup; recheck identity before reading saved state.
    window.addEventListener('pageshow',event=>{
        if(!event.persisted)return;
        const order=document.getElementById('OrderPopup');
        if(order?.open)order.close();
        started=false;
        location.reload();
    });
    setInterval(()=>{ageRows();updateHealth();if(snapshot&&selected)renderFocus();},1000);
    // Load both catalogs before connecting; a strategy-list error must not hide otherwise available quotes.
    // A link to a recorded strategy run opens the Strategy runs section with that run loaded.
    if(explicit&&incoming.get('runId')&&document.getElementById('watch-runs'))document.getElementById('watch-runs').open=true;
    el('search').value=(savedDesk?.search??incoming.get('search')??'').slice(0,80);
    const initialSort=savedDesk?.sort??incoming.get('sort');
    if([...el('sort').options].some(option=>option.value===initialSort))el('sort').value=initialSort;
    setView(savedDesk?.view??incoming.get('view'));
    syncTableStrategyState();
    // Publishes where the three Desk columns start (below the top bar, status strip, sub-tabs and toolbar) as
    // --desk-grid-top, so the CSS can give the columns and chart exactly the remaining screen height even when the
    // status strip wraps to a second line. Re-measured when the page or the strip changes size.
    function syncDeskGridTop(){
        const grid=desk.querySelector('.watch-grid');
        if(!grid)return;
        const top=Math.round(grid.getBoundingClientRect().top+window.scrollY);
        document.documentElement.style.setProperty('--desk-grid-top',top+'px');
    }
    syncDeskGridTop();
    window.addEventListener('resize',syncDeskGridTop);
    if(window.ResizeObserver){
        const observer=new ResizeObserver(syncDeskGridTop);
        for(const node of [document.querySelector('.regime-pulse-strip'),document.querySelector('.topbar'),desk.querySelector('.watch-toolbar')])if(node)observer.observe(node);
    }
    el('technicals-block')?.addEventListener('click', event => {
        const pill = event.target.closest('[data-highlight-key]');
        if (pill) toggleDeskHighlight(pill.dataset.highlightKey);
    });
    el('technicals-block')?.addEventListener('keydown', event => {
        if (event.key !== 'Enter' && event.key !== ' ') return;
        const pill = event.target.closest('[data-highlight-key]');
        if (!pill) return;
        event.preventDefault();
        toggleDeskHighlight(pill.dataset.highlightKey);
    });
    for (const tab of desk.querySelectorAll('[data-desk-pane]')) {
        tab.addEventListener('click', () => setActiveDeskPane(tab.dataset.deskPane));
    }
    const initialPage=Number(savedDesk?.page??incoming.get('page'));
    // The same list opened again within half an hour keeps its order, so the selected stock is still on its page.
    if(savedDesk?.listView)listView=savedDesk.listView;
    if(Number.isInteger(initialPage)&&initialPage>=0&&initialPage<=10000)page=initialPage;

    // Validate sources and exact strategy identities against current catalogs on first entry and retry.
    async function start(){
        try{
            const requested=started?captureDeskReturn():savedDesk;
            const source=started?requested.source:savedDesk?.source??incoming.get('source')??(reviewKey?'prepared':explicit?'all':'');
            await sources(source,!requested);
            const strategy=new URLSearchParams(incoming);
            if(requested){
                for(const key of strategyKeys){
                    if(requested[key])strategy.set(key,requested[key]);else strategy.delete(key);
                }
            }
            try{await loadStrategies(strategy);}
            catch(error){strategyLoadError=error.message;strategyChoices=[];el('strategy').replaceChildren(new Option('Select a strategy',''));}
            started=true;
            const restore=source===el('source').value?requested:null;
            if(source!==el('source').value)page=0;
            connect(restore,rememberedEntry||!!requested);
        }catch(e){text('connection',e.message);el('empty').querySelector('strong').textContent='Sources unavailable';el('retry').hidden=false;}
    }
    // Steps through visible stock rows on ArrowDown/ArrowUp without hijacking text inputs or modified keystrokes.
    function stepWatchRowSelection(event) {
        if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
        if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
        const target = event.target;
        if (target instanceof HTMLElement && (target.isContentEditable || target.closest('input, textarea, select'))) return;
        const rows = [...el('rows').querySelectorAll('tr[data-symbol]')];
        if (!rows.length) return;
        event.preventDefault();
        const currentIndex = rows.findIndex(row => row.dataset.symbol === selected);
        const nextIndex = currentIndex === -1
            ? (event.key === 'ArrowDown' ? 0 : rows.length - 1)
            : (event.key === 'ArrowDown' ? Math.min(rows.length - 1, currentIndex + 1) : Math.max(0, currentIndex - 1));
        const nextRow = rows[nextIndex];
        if (!nextRow?.dataset.symbol) return;
        selectStock(nextRow.dataset.symbol, false);
        nextRow.scrollIntoView({ block: 'nearest' });
        if (document.activeElement?.closest?.('tr[data-symbol]')) {
            nextRow.querySelector('.watch-symbol-button')?.focus({ preventScroll: true });
        }
    }
    document.querySelector('.watch-table-scroll')?.addEventListener('keydown', stepWatchRowSelection);
    el('retry').onclick=start;start();
})();
