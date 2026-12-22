# XML

XML of any size opens as a collapsible tree, indexed in the background so even a multi-gigabyte
file opens at once.

- **The path bar** shows the XPath of the selected node, spelled with the document's own
  namespace prefixes. **Go to** (<kbd>Ctrl</kbd>+<kbd>L</kbd> / <kbd>Cmd</kbd>+<kbd>L</kbd>) takes
  an XPath and jumps there.
- **Attribute lines**, on the toolbar, puts each attribute of an open element on its own line. A
  default `xmlns` stays beside the element's name, and a collapsed element stays on one line.
- **Copy** a node's value or its XPath, or from the right-click menu an attribute's value, its name
  and value, or all of an element's attributes.
- **Search** the whole document, with optional indent guides to follow the nesting.
- Whitespace between elements is hidden, so the tree shows the content rather than the
  indentation.

The file is read as UTF-8. A file that declares a different encoding opens with a note saying so.
