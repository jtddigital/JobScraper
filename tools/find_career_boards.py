"""
Finds which job platform companies use and verifies each board against the platform's own API.

    python tools/find_career_boards.py candidates.txt results.json

candidates.txt has one "Company Name|domain.com|category" per line (domain may be empty; category is free text, e.g.
p = pharma/biotech, s = pharma services). For each company it crawls the careers pages (falling back to curl when a site
refuses Python's client) looking for Greenhouse, Lever, Ashby, SmartRecruiters, Workday, Workable, BambooHR, Rippling,
Jobvite, Paylocity, UKG, Oracle, Phenom, Eightfold, SuccessFactors and Radancy boards; when the crawl finds none it tries
guessed board names on Greenhouse, Lever, Ashby, Workable and SmartRecruiters.

Each verified board in results.json has a job count, sample titles and a "pharma" score (share of titles that look like
pharma/biotech jobs). ALWAYS review guessed matches ("source": "guess"), low scores, and boards whose name differs from
the company: a careers page can link to a partner's board, and a guessed name can belong to an unrelated company.
"""
import gzip, json, re, ssl, subprocess, sys, urllib.parse, urllib.request, zlib
from concurrent.futures import ThreadPoolExecutor

UA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36"
CTX = ssl.create_default_context()


def _urllib(url, data=None, headers=None, timeout=15):
    h = {"User-Agent": UA, "Accept": "text/html,application/json;q=0.9,*/*;q=0.8", "Accept-Encoding": "gzip, deflate",
         "Accept-Language": "en-US,en;q=0.9"}
    if headers: h.update(headers)
    req = urllib.request.Request(url, data=data, headers=h)
    with urllib.request.urlopen(req, timeout=timeout, context=CTX) as r:
        body = r.read()
        enc = r.headers.get("Content-Encoding", "")
        if enc == "gzip": body = gzip.decompress(body)
        elif enc == "deflate": body = zlib.decompress(body)
        return r.geturl(), body.decode("utf-8", "replace")


def _curl(url, timeout=20):
    r = subprocess.run(["curl", "-sL", "--compressed", "--max-time", str(timeout), "-A", UA, "-H", "Accept-Language: en-US,en;q=0.9",
                        "-w", "\n@@URL@@%{url_effective}@@%{http_code}", url], capture_output=True, timeout=timeout + 5)
    out = r.stdout.decode("utf-8", "replace")
    m = re.search(r"\n@@URL@@(.*)@@(\d+)$", out)
    if not m or not m.group(2).startswith("2"): return None
    return m.group(1), out[:m.start()]


def get_page(url):
    """(final_url, html) or None. Falls back to curl (different TLS stack) when urllib is refused."""
    try:
        return _urllib(url)
    except Exception:
        try:
            return _curl(url)
        except Exception:
            return None


def get_json(url, data=None, headers=None):
    try:
        _, b = _urllib(url, data, {"Accept": "application/json", **(headers or {})})
        return json.loads(b)
    except Exception:
        return None


# ---------- signature extraction ----------
LINK_SIGS = [
    ("greenhouse", r"(?:boards|job-boards)(?:\.eu)?\.greenhouse\.io/(?:embed/job_board(?:/js)?\?(?:[^\"'\s]*&)?for=)?([A-Za-z0-9_-]+)"),
    ("greenhouse", r"boards-api\.greenhouse\.io/v1/boards/([A-Za-z0-9_-]+)"),
    ("lever", r"jobs\.(?:eu\.)?lever\.co/([A-Za-z0-9._-]+)"),
    ("ashby", r"jobs\.ashbyhq\.com/([A-Za-z0-9._%-]+)"),
    ("smartrecruiters", r"(?:jobs|careers)\.smartrecruiters\.com/([A-Za-z0-9_-]+)"),
    ("workday", r"([A-Za-z0-9-]+)\.(wd\d+)\.myworkdayjobs\.com/(?:[a-z]{2}-[A-Z]{2}/)?([A-Za-z0-9_-]+)"),
    ("workable", r"apply\.workable\.com/(?!api\b|j/)([A-Za-z0-9_-]+)"),
    ("bamboohr", r"https?://([a-z0-9-]+)\.bamboohr\.com"),
    ("rippling", r"ats\.rippling\.com/([A-Za-z0-9_-]+)"),
    ("jobvite", r"jobs\.jobvite\.com/(?!__assets__)([A-Za-z0-9_-]+)"),
    ("paylocity", r"recruiting\.paylocity\.com/recruiting/jobs/(?:All|Details)/([0-9a-fA-F-]{36})"),
    ("ukg", r"(recruiting\d*\.ultipro\.com)/([A-Za-z0-9]+)/JobBoard/([0-9a-fA-F-]{36})"),
    ("oracle", r"([a-z0-9.-]+\.oraclecloud\.com)/hcmUI/CandidateExperience/[a-z-]+/sites/([A-Za-z0-9_]+)"),
]
OTHER_SIGS = {
    "icims": r"([a-z0-9-]+\.icims\.com)", "taleo": r"([a-z0-9-]+\.taleo\.net)", "avature": r"([a-z0-9.-]+\.avature\.net)",
    "dayforce": r"(dayforcehcm\.com/[A-Za-z0-9/_-]*)", "adp": r"(workforcenow\.adp\.com|myjobs\.adp\.com)",
    "teamtailor": r"([a-z0-9-]+\.teamtailor\.com)", "personio": r"([a-z0-9-]+\.jobs\.personio\.(?:de|com))",
    "recruitee": r"([a-z0-9-]+\.recruitee\.com)", "breezy": r"([a-z0-9-]+\.breezy\.hr)", "pinpoint": r"([a-z0-9-]+\.pinpointhq\.com)",
    "sf_classic": r"(career\d*\.successfactors\.(?:com|eu)/career\?[^\"'\s<>]*company=[A-Za-z0-9_]+)", "jazzhr": r"([a-z0-9-]+\.applytojob\.com)",
}
BAD = {"embed", "js", "job_board", "v1", "jobs", "assets", "static", "wday", "en-US", "favicon.ico", "css", "images", "www", "api",
       "cdn", "careers", "help", "support", "marketing", "app", "login", "static2", "resources", "cdn-assets"}


def host_of(url): return urllib.parse.urlparse(url).netloc.lower()


def scan(url, html, found, other):
    text = html + " " + url
    for ats, pat in LINK_SIGS:
        for m in re.finditer(pat, text):
            g = m.groups()
            if ats == "workday":
                if g[2] in BAD or g[0].lower() in BAD: continue
                found.add(("workday", g[0].lower(), g[1], g[2]))
            elif ats == "ukg":
                found.add(("ukg", g[0].lower(), g[1], g[2].lower()))
            elif ats == "oracle":
                found.add(("oracle", g[0].lower(), g[1]))
            elif ats == "paylocity":
                found.add(("paylocity", g[0].lower()))
            else:
                tok = urllib.parse.unquote(g[0]).rstrip(".")
                if tok.lower() not in BAD: found.add((ats, tok))
    page_host = host_of(url)
    if "phApp" in html or "cdn.phenom" in html:
        ref = re.search(r'"refNum"\s*:\s*"([A-Za-z0-9]+)"', html)
        country = re.search(r'"country"\s*:\s*"([a-z]{2,8})"', html)
        locale = re.search(r'"locale"\s*:\s*"([a-z]{2})_([a-z]{2,8})"', html)
        if ref:
            found.add(("phenom", page_host, ref.group(1), country.group(1) if country else (locale.group(2) if locale else "us"),
                       locale.group(1) if locale else "en"))
    if "eightfold" in html:
        dom = re.search(r'(?:domain=|domain&#34;:\s*&#34;|"domain"\s*:\s*")([a-z0-9-]+(?:\.[a-z0-9-]+)+)', html)
        ef = re.search(r"([a-z0-9-]+\.eightfold\.ai)", html)
        if dom: found.add(("eightfold", ef.group(1) if ef and "vs-errors" not in ef.group(1) else page_host, dom.group(1)))
    if re.search(r"/platform/js/j2w/|rmkcdn|jobs2web|sitebuilderframework", html):
        found.add(("successfactors", page_host))
    if re.search(r"tbcdn\.talentbrew\.com|radancy|data-company-site-id", html, re.I) and "search-jobs" in html:
        found.add(("radancy", page_host))
    for k, p in OTHER_SIGS.items():
        m = re.search(p, html, re.I)
        if m and "www.icims.com" not in m.group(0): other.setdefault(k, m.group(0)[:150])


LINK = re.compile(r"""href=["']([^"'#]+)["'][^>]*>(.{0,200}?)</a""", re.I | re.S)


def career_links(html, base):
    out = []
    for href, text in LINK.findall(html):
        t = re.sub(r"<[^>]+>", " ", text).lower()
        if re.search(r"career|jobs|join[- ]?(us|our)|openings|opportunit|work[- ]with|positions|vacanc|talent", href.lower() + " " + t):
            u = urllib.parse.urljoin(base, href.strip())
            if u.startswith("http") and not re.search(r"\.(pdf|jpg|png|zip)$|linkedin|facebook|twitter|instagram|youtube|glassdoor|indeed", u, re.I):
                out.append(u)
    return out


STRONG = {"greenhouse", "lever", "ashby", "smartrecruiters", "workday", "workable", "bamboohr", "rippling", "jobvite", "paylocity",
          "ukg", "oracle", "phenom", "eightfold", "successfactors", "radancy"}


def crawl(domain):
    found, other, visited = set(), {}, set()
    if not domain: return found, other
    d = domain.lower()
    bare = d[4:] if d.startswith("www.") else d
    www = bare if bare.count(".") > 1 and not bare.endswith((".co.uk", ".co.jp", ".com.au")) else "www." + bare
    queue = [f"https://{www}/", f"https://{www}/careers", f"https://{www}/careers/", f"https://{www}/en/careers",
             f"https://careers.{bare}/", f"https://jobs.{bare}/", f"https://{www}/join-us", f"https://{www}/company/careers"]
    budget = 14
    while queue and budget > 0:
        u = queue.pop(0)
        if u in visited: continue
        visited.add(u)
        page = get_page(u)
        if not page: continue
        budget -= 1
        final, html = page
        visited.add(final)
        scan(final, html, found, other)
        if any(f[0] in STRONG for f in found) and budget < 12:
            break
        links = career_links(html, final)
        links.sort(key=lambda x: 0 if re.search(r"myworkday|greenhouse|lever\.co|ashby|smartrecruiters|workable|bamboohr|rippling|jobvite|paylocity|ultipro|oraclecloud|search|openings|jobs", x, re.I) else 1)
        for l in links[:8]:
            if l not in visited: queue.append(l)
    return found, other


# ---------- verification (returns dict with count, titles, name) ----------
def v_greenhouse(tok):
    meta = get_json(f"https://boards-api.greenhouse.io/v1/boards/{tok}")
    jobs = get_json(f"https://boards-api.greenhouse.io/v1/boards/{tok}/jobs")
    if not meta or not jobs: return None
    return {"count": len(jobs.get("jobs", [])), "titles": [j["title"] for j in jobs["jobs"][:25]], "name": meta.get("name")}


def v_lever(tok):
    j = get_json(f"https://api.lever.co/v0/postings/{tok}?mode=json")
    if not isinstance(j, list): return None
    return {"count": len(j), "titles": [x.get("text", "") for x in j[:25]], "text": json.dumps(j[:3]).lower()[:30000]}


def v_ashby(tok):
    j = get_json(f"https://api.ashbyhq.com/posting-api/job-board/{tok}")
    if not j or "jobs" not in j: return None
    return {"count": len(j["jobs"]), "titles": [x.get("title", "") for x in j["jobs"][:25]], "text": json.dumps(j["jobs"][:3]).lower()[:30000]}


def v_smartrecruiters(tok):
    j = get_json(f"https://api.smartrecruiters.com/v1/companies/{tok}/postings?limit=25")
    if not j or "totalFound" not in j: return None
    c = j.get("content", [])
    return {"count": j["totalFound"], "titles": [x.get("name", "") for x in c], "name": (c[0].get("company", {}).get("name") if c else None)}


def v_workday(tenant, wd, site):
    body = json.dumps({"appliedFacets": {}, "limit": 20, "offset": 0, "searchText": ""}).encode()
    j = get_json(f"https://{tenant}.{wd}.myworkdayjobs.com/wday/cxs/{tenant}/{site}/jobs", body, {"Content-Type": "application/json"})
    if not j or "total" not in j: return None
    return {"count": j["total"], "titles": [x.get("title", "") for x in j.get("jobPostings", [])]}


def v_workable(acct):
    j = get_json(f"https://apply.workable.com/api/v1/widget/accounts/{acct}")
    if not j or "jobs" not in j: return None
    return {"count": len(j["jobs"]), "titles": [x.get("title", "") for x in j["jobs"][:25]], "name": j.get("name")}


def v_bamboohr(sub):
    j = get_json(f"https://{sub}.bamboohr.com/careers/list")
    if not j or "result" not in j: return None
    return {"count": len(j["result"]), "titles": [x.get("jobOpeningName", "") for x in j["result"][:25]]}


def v_rippling(slug):
    j = get_json(f"https://api.rippling.com/platform/api/ats/v1/board/{slug}/jobs")
    if not isinstance(j, list): return None
    return {"count": len(j), "titles": [x.get("name", "") for x in j[:25]]}


def v_jobvite(co):
    p = get_page(f"https://jobs.jobvite.com/{co}/jobs")
    if not p: return None
    titles = [re.sub(r"<[^>]+>", "", t).strip() for t in re.findall(r'class="jv-job-list-name">\s*<a[^>]*>(.*?)</a>', p[1], re.S)]
    return {"count": len(titles), "titles": titles[:25]} if titles else None


def v_paylocity(guid):
    p = get_page(f"https://recruiting.paylocity.com/recruiting/jobs/All/{guid}")
    if not p: return None
    m = re.search(r"window\.pageData\s*=\s*(\{.*\});\s*</script>", p[1], re.S)
    if not m: return None
    try: data = json.loads(m.group(1))
    except Exception: return None
    jobs = data.get("Jobs") or []
    return {"count": len(jobs), "titles": [x.get("JobTitle", "") for x in jobs[:25]]}


def v_ukg(host, tenant, guid):
    body = json.dumps({"opportunitySearch": {"Top": 25, "Skip": 0, "QueryString": "", "OrderBy": [], "Filters": []}, "matchCriteria": {}}).encode()
    j = get_json(f"https://{host}/{tenant}/JobBoard/{guid}/JobBoardView/LoadSearchResults", body, {"Content-Type": "application/json"})
    if not j or "opportunities" not in j: return None
    return {"count": j.get("totalCount", len(j["opportunities"])), "titles": [x.get("Title", "") for x in j["opportunities"]]}


def v_oracle(host, site):
    j = get_json(f"https://{host}/hcmRestApi/resources/latest/recruitingCEJobRequisitions?onlyData=true&expand=requisitionList&finder=findReqs;siteNumber={site},limit=25,offset=0")
    try:
        it = j["items"][0]
        return {"count": it.get("TotalJobsCount", 0), "titles": [x.get("Title", "") for x in it.get("requisitionList", [])]}
    except Exception:
        return None


def v_phenom(host, ref, country, lang):
    body = json.dumps({"lang": f"{lang}_{country}", "deviceType": "desktop", "country": country, "pageName": "search-results", "ddoKey": "refineSearch",
                       "sortBy": "", "subsearch": "", "from": 0, "jobs": True, "counts": False, "all_fields": [], "size": 25, "clearAll": False,
                       "jdsource": "facets", "isSliderEnable": False, "pageId": "page20", "siteType": "external", "keywords": "", "global": True,
                       "selected_fields": {}, "locationData": {}, "refNum": ref}).encode()
    j = get_json(f"https://{host}/widgets", body, {"Content-Type": "application/json"})
    try:
        rs = j["refineSearch"]
        return {"count": rs.get("totalHits", 0), "titles": [x.get("title", "") for x in rs["data"]["jobs"]]}
    except Exception:
        return None


def v_eightfold(host, domain):
    j = get_json(f"https://{host}/api/apply/v2/jobs?domain={domain}&start=0&num=10")
    if not j or "positions" not in j: return None
    return {"count": j.get("count", len(j["positions"])), "titles": [x.get("posting_name") or x.get("name", "") for x in j["positions"]]}


def v_successfactors(host):
    p = get_page(f"https://{host}/search/?q=&locale=en_US&startrow=0")
    if not p: return None
    titles = [re.sub(r"\s+", " ", t).strip() for t in re.findall(r'class="jobTitle-link[^"]*"[^>]*>([^<]+)</a>', p[1])]
    titles = list(dict.fromkeys(titles))
    total = re.search(r"of\s*<b>(\d+)</b>|of (\d+) Jobs", p[1])
    count = int(next(g for g in total.groups() if g)) if total else len(titles)
    return {"count": count, "titles": titles[:25]} if titles else None


def v_radancy(host):
    q = ("ActiveFacetID=0&CurrentPage=1&RecordsPerPage=25&Distance=50&RadiusUnitType=0&ShowRadius=False&IsPagination=False&SearchResultsModuleName=Search+Results"
         "&SearchFiltersModuleName=Search+Filters&SortCriteria=0&SortDirection=0&SearchType=5")
    j = get_json(f"https://{host}/search-jobs/results?{q}", headers={"X-Requested-With": "XMLHttpRequest"})
    if not j or not isinstance(j.get("results"), str): return None
    h = j["results"]
    titles = [re.sub(r"<[^>]+>|\s+", " ", t).strip() for t in re.findall(r"<h2[^>]*>(.*?)</h2>", h, re.S)]
    total = re.search(r'data-total-results="(\d+)"', h)
    n = int(total.group(1)) if total else len(titles)
    return {"count": n, "titles": titles[:25]} if n else None


VERIFY = {"greenhouse": v_greenhouse, "lever": v_lever, "ashby": v_ashby, "smartrecruiters": v_smartrecruiters, "workday": v_workday,
          "workable": v_workable, "bamboohr": v_bamboohr, "rippling": v_rippling, "jobvite": v_jobvite, "paylocity": v_paylocity,
          "ukg": v_ukg, "oracle": v_oracle, "phenom": v_phenom, "eightfold": v_eightfold, "successfactors": v_successfactors, "radancy": v_radancy}

PHARMA = re.compile(r"clinic|regulat|pharm|scien|biolog|chemi|medical|drug|\bgmp\b|\bcmc\b|toxic|translational|oncolog|immun|therap|biostat|"
                    r"vigilance|formulation|analytical|discovery|bioprocess|antibod|assay|\bmsl\b|in vivo|in vitro|protein|genom|cell|gene|"
                    r"biotech|patient|qc |quality control|quality assurance|validation|manufactur|r&d|research|lab|aseptic|sterile|trial|"
                    r"market access|medic|health|dossier|safety|bioinformatic|computational biology|molecul|vaccine|plasma|patholog", re.I)


def pharma_score(titles):
    titles = [t for t in titles if t]
    if not titles: return 0.0
    return sum(1 for t in titles if PHARMA.search(t)) / len(titles)


def slugs(name, domain):
    base = re.sub(r"[^a-z0-9 ]", "", name.lower().replace("&", "and"))
    words = base.split()
    stem = domain.split(".")[-2] if domain and domain.count(".") >= 1 else ""
    cands = ["".join(words), words[0] if words else "", stem, "-".join(words), "".join(words[:2]),
             "".join(words) + "inc", (words[0] + "therapeutics") if words else "", (words[0] + "bio") if words else ""]
    out = []
    for c in cands:
        if c and c not in out and len(c) > 2: out.append(c)
    return out


def keyword(name):
    stop = {"the", "pharmaceuticals", "pharmaceutical", "pharma", "therapeutics", "biosciences", "bio", "biotechnology", "medicines", "inc",
            "and", "biopharma", "biotherapeutics", "oncology", "sciences", "group", "laboratories", "labs", "health", "corporation", "plc", "ag"}
    w = [x for x in re.sub(r"[^a-z0-9 ]", "", name.lower()).split() if x not in stop]
    return w[0] if w else name.lower().split()[0]


def process(line):
    parts = [p.strip() for p in line.split("|")]
    name, domain, cat = parts[0], (parts[1] if len(parts) > 1 else ""), (parts[2] if len(parts) > 2 and parts[2] else "p")
    res = {"name": name, "domain": domain, "cat": cat, "verified": [], "other": {}, "signals": []}
    found, other = crawl(domain)
    res["other"], res["signals"] = other, sorted(map(list, found))
    for f in found:
        try:
            v = VERIFY[f[0]](*f[1:])
        except Exception:
            v = None
        if v and v.get("count", 0) > 0:
            v.pop("text", None)
            res["verified"].append({"ats": f[0], "args": list(f[1:]), "source": "crawl", "pharma": round(pharma_score(v["titles"]), 2), **v})
    if not res["verified"]:
        kw = keyword(name)
        for s in slugs(name, domain):
            hit = None
            g = v_greenhouse(s)
            if g and g["count"] > 0 and kw in (g.get("name") or "").lower(): hit = ("greenhouse", g)
            if not hit:
                l = v_lever(s)
                if l and l["count"] > 0 and kw in l.get("text", ""): hit = ("lever", l)
            if not hit:
                a = v_ashby(s)
                if a and a["count"] > 0 and kw in a.get("text", ""): hit = ("ashby", a)
            if not hit:
                w = v_workable(s)
                if w and w["count"] > 0 and kw in (w.get("name") or "").lower(): hit = ("workable", w)
            if not hit:
                sr = v_smartrecruiters(s)
                if sr and sr["count"] > 0 and kw in (sr.get("name") or "").lower(): hit = ("smartrecruiters", sr)
            if hit:
                v = hit[1]; v.pop("text", None)
                res["verified"].append({"ats": hit[0], "args": [s], "source": "guess", "pharma": round(pharma_score(v["titles"]), 2), **v})
                break
    return res


if __name__ == "__main__":
    lines = [l.strip() for l in open(sys.argv[1], encoding="utf-8") if l.strip() and not l.startswith("#")]
    seen, uniq = set(), []
    for l in lines:
        k = l.split("|")[0].strip().lower()
        if k not in seen: seen.add(k); uniq.append(l)
    with ThreadPoolExecutor(20) as ex:
        results = list(ex.map(process, uniq))
    json.dump(results, open(sys.argv[2], "w", encoding="utf-8"), indent=1)
    from collections import Counter
    ok = [r for r in results if r["verified"]]
    print(f"{len(ok)}/{len(results)} verified")
    print(Counter(v["ats"] for r in ok for v in r["verified"][:1]))
    print("unsupported platforms among unverified:", Counter(k for r in results if not r["verified"] for k in r["other"]))
