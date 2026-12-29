# Makes the test drive's files: Falcon/*, the documents scenarios/office-files.json and
# the pdf-*.json scenarios read, and Osprey/*, the old formats scenarios/old-office-files.json
# reads.
# All the content is made up. Run it in the sandbox image, which has the libraries, from the
# repository root:
#
#   docker run --rm -v "$PWD/tools/RockBot.TestMcp/Drive:/out" -w /out --entrypoint python3 \
#     rockbot-sandbox:dev make-files.py
#
# It prints the answers the scenario expects; change the scenario if they change.
import datetime
import os
import random
import subprocess
import tempfile

from docx import Document
from openpyxl import Workbook
from pptx import Presentation
from pptx.util import Inches, Pt
from reportlab.graphics.charts.barcharts import VerticalBarChart
from reportlab.graphics.shapes import Drawing, Rect
from reportlab.lib.colors import firebrick, seagreen, steelblue
from reportlab.lib.pagesizes import letter
from reportlab.lib.styles import getSampleStyleSheet
from reportlab.platypus import PageBreak, Paragraph, SimpleDocTemplate, Spacer

OUT = "Falcon"

# Word: a project brief, with the budget in a table.
doc = Document()
doc.core_properties.created = datetime.datetime(2026, 11, 2)
doc.add_heading("Project Falcon: brief", 0)
doc.add_paragraph(
    "Falcon replaces the order-tracking system used by the warehouse teams. The project lead is "
    "Dana Ruiz; Pat Okafor owns testing.")
doc.add_heading("Schedule", 1)
doc.add_paragraph("Design ends on 15 January 2027. The planned launch date is 14 April 2027.")
doc.add_heading("Budget by phase", 1)
table = doc.add_table(rows=1, cols=2)
table.rows[0].cells[0].text = "Phase"
table.rows[0].cells[1].text = "Budget (USD)"
for phase, amount in [("Design", 42500), ("Build", 118300), ("Test", 37900), ("Rollout", 21600)]:
    row = table.add_row().cells
    row[0].text = phase
    row[1].text = f"{amount:,}"
doc.add_paragraph("A contingency of 10% is held outside these figures.")
doc.save(f"{OUT}/Falcon brief.docx")

# Excel: 3,000 orders (too many to read whole into the context), a summary of them by region and
# month, and targets. APAC is weighted so that it leads; its target is set just above its total.
regions = ["Americas", "EMEA", "APAC"]
rng = random.Random(978)
rows = []
big_september = 0
totals = {r: [0.0, 0.0, 0.0] for r in regions}
for n in range(1, 3001):
    date = datetime.date(2026, 7, 1) + datetime.timedelta(days=rng.randrange(92))
    region = rng.choices(regions, weights=[32, 30, 38])[0]
    amount = round(rng.lognormvariate(7.2, 0.9), 2)
    rows.append([f"FA-{n:05d}", date, region, amount])
    totals[region][date.month - 7] += amount
    if date.month == 9 and region == "EMEA" and amount > 5000:
        big_september += 1
months = {r: [round(v) for v in totals[r]] for r in regions}
q3 = {r: sum(months[r]) for r in regions}
target = {r: round(q3[r] * f, -4) for r, f in [("Americas", 0.95), ("EMEA", 0.97), ("APAC", 1.03)]}

book = Workbook()
summary = book.active
summary.title = "Q3 by region"
summary.append(["Region", "July", "August", "September"])
for region in regions:
    summary.append([region, *months[region]])
targets = book.create_sheet("Targets")
targets.append(["Region", "Q3 target"])
for region in regions:
    targets.append([region, int(target[region])])
orders = book.create_sheet("Orders")
orders.append(["Order", "Date", "Region", "Amount (USD)"])
for row in rows:
    orders.append(row)
book.save(f"{OUT}/Q3 sales.xlsx")

# PowerPoint: the date the question needs is only in the speaker notes.
deck = Presentation()
title = deck.slides.add_slide(deck.slide_layouts[0])
title.shapes.title.text = "Falcon: board update"
title.placeholders[1].text = "December 2026"
people = deck.slides.add_slide(deck.slide_layouts[1])
people.shapes.title.text = "Team"
people.placeholders[1].text = "Headcount grew from 47 to 53 this quarter.\nTwo open roles: QA lead, data engineer."
risks = deck.slides.add_slide(deck.slide_layouts[1])
risks.shapes.title.text = "Risks"
risks.placeholders[1].text = "Display panel supply\nWarehouse Wi-Fi coverage"
risks.notes_slide.notes_text_frame.text = (
    "Say that the next board meeting moved to 9 February 2027, and that the panel supplier "
    "confirms volumes on 20 January.")
deck.save(f"{OUT}/Board update.pptx")

# PDF: a text PDF of two pages; the figures are on the second.
styles = getSampleStyleSheet()
story = [
    Paragraph("Supply agreement: Northwind Panels and Falcon", styles["Title"]),
    Paragraph("This agreement covers display panels for the Falcon handheld units.", styles["BodyText"]),
    Spacer(1, 12),
    Paragraph("1. Term. Two years from 1 January 2027.", styles["BodyText"]),
    Paragraph("2. Volumes. 4,800 panels a quarter, confirmed in writing each quarter.", styles["BodyText"]),
    PageBreak(),
    Paragraph("3. Late delivery. For each full week a delivery is late, the supplier credits 1.5% of "
              "that order's value, up to 12% of it.", styles["BodyText"]),
    Paragraph("4. Price. USD 61.40 a panel, fixed for the first year.", styles["BodyText"]),
]
SimpleDocTemplate(f"{OUT}/Supply agreement.pdf", pagesize=letter,
                  title="Supply agreement", invariant=1).build(story)

# PDF: a page full of text with a chart drawn as vectors, so its values are in neither the text nor
# an embedded image; only the drawn page shows them.
returns = [("July", 120), ("August", 185), ("September", 95), ("October", 310), ("November", 240), ("December", 150)]
chart = VerticalBarChart()
chart.x, chart.y, chart.width, chart.height = 40, 30, 380, 170
chart.data = [[units for _, units in returns]]
chart.categoryAxis.categoryNames = [month for month, _ in returns]
chart.valueAxis.valueMin, chart.valueAxis.valueMax, chart.valueAxis.valueStep = 0, 350, 50
chart.bars[0].fillColor = steelblue
figure = Drawing(450, 215)
figure.add(chart)
background = (
    "Returned handheld units are logged at the warehouse dock, checked against the original order and "
    "sent to the repair bench within two working days. Each unit is tested for display, battery and "
    "radio faults, and the result is recorded with the serial number. Units with no fault found go "
    "back into stock after a battery replacement. Units with a display fault are held for the panel "
    "supplier's monthly inspection, and the rest are repaired on site or scrapped. ")
SimpleDocTemplate(f"{OUT}/Returns report.pdf", pagesize=letter, title="Returns report", invariant=1).build([
    Paragraph("Falcon handheld units: returns report", styles["Title"]),
    Paragraph(background, styles["BodyText"]),
    Paragraph("Figure 1 shows the units returned each month in the second half of 2026.", styles["BodyText"]),
    figure,
    Paragraph("Figure 1. Units returned by month.", styles["BodyText"]),
    Paragraph(background + "The process did not change during the period, so the months can be compared.", styles["BodyText"]),
])

# PDF: 90 pages of text, one with a small bar chart that has no words, so searching the text or the
# embedded images can't find it.
log_rng = random.Random(1034)
log_words = background.replace(".", "").replace(",", "").lower().split()
log = []
for n in range(1, 91):
    log.append(Paragraph(f"Falcon operations log: day {n}", styles["Heading2"]))
    for _ in range(5):
        log.append(Paragraph(" ".join(log_rng.choices(log_words, k=70)).capitalize() + ".", styles["BodyText"]))
    if n == 71:
        bars = Drawing(300, 150)
        for x, height, color in [(20, 90, seagreen), (110, 40, firebrick), (200, 130, steelblue)]:
            bars.add(Rect(x, 5, 50, height, fillColor=color, strokeColor=None))
        log.append(bars)
    log.append(PageBreak())
SimpleDocTemplate(f"{OUT}/Operations log.pdf", pagesize=letter, title="Operations log", invariant=1).build(log)

# The old formats: small files made in the new ones, then converted by LibreOffice.
with tempfile.TemporaryDirectory() as temp:
    doc = Document()
    doc.add_heading("Osprey: site survey", 0)
    doc.add_paragraph("Survey of the Harbor Street building, 6 May 2009. The surveyor was Lee Marsh.")
    table = doc.add_table(rows=1, cols=2)
    table.rows[0].cells[0].text = "Area"
    table.rows[0].cells[1].text = "Floor load (kg per square metre)"
    for area, load in [("Loading dock", 2150), ("Main hall", 1275), ("Mezzanine", 480)]:
        row = table.add_row().cells
        row[0].text = area
        row[1].text = f"{load:,}"
    # A .doc that ends with a table loses it; Word always has a paragraph after one.
    doc.add_paragraph("Loads were measured with the building empty.")
    doc.save(f"{temp}/Site survey.docx")

    book = Workbook()
    parts = book.active
    parts.title = "Parts"
    parts.append(["Part", "Quantity", "Unit cost (USD)"])
    for part in [("Shelf unit", 64, 212.5), ("Conveyor section", 18, 1340), ("Safety rail", 42, 88.25)]:
        parts.append(part)
    book.save(f"{temp}/Parts list.xlsx")

    deck = Presentation()
    for heading, body in [("Osprey kickoff", "May 2009"), ("Milestones", "Racking installed: 17 August 2009\nGo-live: 5 October 2009")]:
        slide = deck.slides.add_slide(deck.slide_layouts[1])
        slide.shapes.title.text = heading
        slide.placeholders[1].text = body
    deck.save(f"{temp}/Kickoff.pptx")

    os.makedirs("Osprey", exist_ok=True)
    for name, old in [("Site survey.docx", "doc"), ("Parts list.xlsx", "xls"), ("Kickoff.pptx", "ppt")]:
        subprocess.run(["soffice", "--headless", "--convert-to", old, "--outdir", "Osprey", f"{temp}/{name}"], check=True)

for region in regions:
    print(f"{region}: Q3 {q3[region]}, target {int(target[region])}, difference {q3[region] - int(target[region])}")
print("Returns:", returns)
print("EMEA September orders over 5000:", big_september)
